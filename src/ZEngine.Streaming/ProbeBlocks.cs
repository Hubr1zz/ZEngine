using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>Where what a region has in a tile of a <see cref="BoxWindow"/> is in the region's file.</summary>
public readonly record struct TileBlock(long Offset, int Length);

/// <summary>Table of contents of a region's file of baked probes or of voxels, by the tile of the window. Tiles it has nothing in are missing.</summary>
public sealed record RegionTiles(string Path, IReadOnlyDictionary<(int X, int Y, int Z), TileBlock> Blocks);

/// <summary>
/// The form in which a region's probes are stored: per tile of the <see cref="ProbeWindow"/> a compressed block that needs
/// no other block. It holds the 17³ probes on and around the tile's cells: one byte each that says how dense the grid is
/// there, then the values of those that were baked (<see cref="ProbeBricks"/>); the rest is interpolated on loading.
/// </summary>
internal static class ProbeBlocks
{
    /// <summary>Change when the layout changes.</summary>
    public const int Version = 2;

    private const int Cells = ProbeWindow.TileCells;
    private const int Edge = Cells + 1;
    private const int Points = Edge * Edge * Edge;
    private const int ShBytes = ProbeVolume.Coefficients * 2;

    /// <summary>Of the byte per probe: the density level, whether its values follow, and whether the region owns it.</summary>
    private const byte LevelMask = 3;
    private const byte StoredFlag = 4;
    private const byte OwnedFlag = 8;

    /// <summary>What a loading thread needs to fill a tile; used again for the next one.</summary>
    public sealed class Buffers
    {
        internal readonly byte[] Kinds = new byte[Points];
        internal readonly byte[] Levels = new byte[Points];
        internal readonly byte[] Stored = new byte[Points * ShBytes];
        internal readonly ProbeVolume Block;

        public Buffers(bool hasTwoStates)
        {
            Block = new ProbeVolume(Vector3.Zero, 1f, Edge, Edge, Edge, ProbeBricks.OfPoints(Edge, Edge, Edge, Levels));
            if (hasTwoStates)
                Block.SplitStates();
            Sh = new byte[(hasTwoStates ? 3 : 2) * ProbeWindow.ProbesPerTile * ShBytes];
        }

        /// <summary>Texels of the tile, see <see cref="ProbeResources.WriteTile"/>.</summary>
        public byte[] Sh { get; }

        public byte[] Aux { get; } = new byte[ProbeWindow.AuxBytesPerTile];

        public void Clear()
        {
            Array.Clear(Sh);
            Array.Clear(Aux);
        }

        /// <summary>Sets of coefficients in the order of the texture.</summary>
        internal float[] Layer(int layer) => layer switch { 0 => Block.ShOpen, 1 => Block.Sky, _ => Block.ShClosed };
    }

    /// <param name="volume">A graded grid with the baked values.</param>
    /// <param name="first">World coordinates of its first probe.</param>
    /// <param name="isStored">Whether a baked probe has its final values.</param>
    /// <param name="isOwned">Whether a probe belongs to the region. The corners it is interpolated from must have final values.</param>
    public static List<((int X, int Y, int Z) Tile, byte[] Data)> Build(ProbeVolume volume, (int X, int Y, int Z) first, bool[] isStored, bool[] isOwned)
    {
        var result = new List<((int, int, int), byte[])>();
        var (x1, y1, z1) = (TileOf(first.X + volume.DimX - 1), TileOf(first.Y + volume.DimY - 1), TileOf(first.Z + volume.DimZ - 1));
        for (var z = TileOf(first.Z); z <= z1; z++)
        {
            for (var y = TileOf(first.Y); y <= y1; y++)
            {
                for (var x = TileOf(first.X); x <= x1; x++)
                {
                    if (Compress(volume, (x * Cells - first.X, y * Cells - first.Y, z * Cells - first.Z), isStored, isOwned) is { } data)
                        result.Add(((x, y, z), data));
                }
            }
        }
        return result;
    }

    private static int TileOf(int probe) => (int)Math.Floor((double)probe / Cells);

    // from = the tile's first probe within the volume; may lie outside of it.
    private static byte[]? Compress(ProbeVolume volume, (int X, int Y, int Z) from, bool[] isStored, bool[] isOwned)
    {
        var kinds = new byte[Points];
        var stored = new List<int>();
        var hasOwned = false;
        for (var i = 0; i < Points; i++)
        {
            var (x, y, z) = (i % Edge, i / Edge % Edge, i / (Edge * Edge));
            var (vx, vy, vz) = (x + from.X, y + from.Y, z + from.Z);
            if (vx < 0 || vy < 0 || vz < 0 || vx >= volume.DimX || vy >= volume.DimY || vz >= volume.DimZ)
                continue;
            var probe = volume.Index(vx, vy, vz);
            kinds[i] = (byte)volume.Bricks!.Level(probe);
            if (isStored[probe])
            {
                kinds[i] |= StoredFlag;
                stored.Add(probe);
            }
            if (!isOwned[probe] || x == Cells || y == Cells || z == Cells)
                continue;
            kinds[i] |= OwnedFlag;
            hasOwned = true;
        }
        if (!hasOwned)
            return null;
        using var bytes = new MemoryStream();
        using (var deflate = new DeflateStream(bytes, CompressionLevel.Fastest, true))
        {
            deflate.Write(kinds);
            foreach (var probe in stored)
                deflate.Write(volume.Aux, probe * ProbeVolume.AuxBytes, ProbeVolume.AuxBytes);
            foreach (var probe in stored)
                deflate.Write(MemoryMarshal.AsBytes(volume.Walls.AsSpan(probe, 1)));
            Write(volume.ShOpen);
            Write(volume.Sky);
            if (volume.HasTwoStates)
                Write(volume.ShClosed);

            void Write(float[] sh)
            {
                Span<byte> halves = stackalloc byte[ShBytes];
                foreach (var probe in stored)
                {
                    ProbeResources.ToHalves(sh.AsSpan(probe * ProbeVolume.Coefficients, ProbeVolume.Coefficients), halves);
                    deflate.Write(halves);
                }
            }
        }
        return bytes.ToArray();
    }

    /// <summary>Reads a block and puts the probes the region owns into the texels of <paramref name="buffers"/>.</summary>
    public static void AddTo(Buffers buffers, Stream compressed)
    {
        using (var inflate = new DeflateStream(compressed, CompressionMode.Decompress, true))
            Read(buffers, inflate);
        var block = buffers.Block;
        block.Bricks!.ExpandAll(block);
        for (var i = 0; i < ProbeWindow.ProbesPerTile; i++)
        {
            var probe = block.Index(i % Cells, i / Cells % Cells, i / (Cells * Cells));
            if ((buffers.Kinds[probe] & OwnedFlag) == 0)
                continue;
            var aux = buffers.Aux.AsSpan(i * ProbeVolume.AuxBytes, ProbeVolume.AuxBytes);
            block.Aux.AsSpan(probe * ProbeVolume.AuxBytes, ProbeVolume.AuxBytes).CopyTo(aux);
            MemoryMarshal.AsBytes(block.Walls.AsSpan(probe, 1)).CopyTo(buffers.Aux.AsSpan(ProbeWindow.ProbesPerTile * ProbeVolume.AuxBytes + i * ProbeVolume.WallBytes));
            aux[1] = ProbeResources.Validity(block.IsValid(probe), block.Bricks.Level(probe), block.Bricks.IsBaked(probe));
            for (var layer = 0; layer * ProbeWindow.ProbesPerTile * ShBytes < buffers.Sh.Length; layer++)
                ProbeResources.ToHalves(buffers.Layer(layer).AsSpan(probe * ProbeVolume.Coefficients, ProbeVolume.Coefficients), buffers.Sh.AsSpan((layer * ProbeWindow.ProbesPerTile + i) * ShBytes, ShBytes));
        }
    }

    private static void Read(Buffers buffers, Stream stream)
    {
        var block = buffers.Block;
        stream.ReadExactly(buffers.Kinds);
        Array.Clear(block.Aux);
        Array.Clear(block.Walls);
        var count = 0;
        for (var i = 0; i < Points; i++)
        {
            // One without values counts as baked: nothing the region owns is made from it.
            var isMissing = (buffers.Kinds[i] & StoredFlag) == 0 && IsOnStep(i, buffers.Kinds[i] & LevelMask);
            buffers.Levels[i] = isMissing ? (byte)0 : (byte)(buffers.Kinds[i] & LevelMask);
            if ((buffers.Kinds[i] & StoredFlag) != 0)
                count++;
        }
        ReadBytes(block.Aux, ProbeVolume.AuxBytes);
        ReadBytes(MemoryMarshal.AsBytes(block.Walls.AsSpan()), ProbeVolume.WallBytes);
        ReadLayer(block.ShOpen);
        ReadLayer(block.Sky);
        if (block.HasTwoStates)
            ReadLayer(block.ShClosed);

        void ReadBytes(Span<byte> values, int size)
        {
            stream.ReadExactly(buffers.Stored.AsSpan(0, count * size));
            var next = 0;
            for (var i = 0; i < Points; i++)
            {
                if ((buffers.Kinds[i] & StoredFlag) != 0)
                    buffers.Stored.AsSpan(next++ * size, size).CopyTo(values[(i * size)..]);
            }
        }

        void ReadLayer(float[] sh)
        {
            stream.ReadExactly(buffers.Stored.AsSpan(0, count * ShBytes));
            Array.Clear(sh);
            var at = 0;
            for (var i = 0; i < Points; i++)
            {
                if ((buffers.Kinds[i] & StoredFlag) == 0)
                    continue;
                for (var c = 0; c < ProbeVolume.Coefficients; c++, at += 2)
                    sh[i * ProbeVolume.Coefficients + c] = (float)BinaryPrimitives.ReadHalfLittleEndian(buffers.Stored.AsSpan(at));
            }
        }
    }

    private static bool IsOnStep(int point, int level) => ((point % Edge | point / Edge % Edge | point / (Edge * Edge)) & ((1 << level) - 1)) == 0;
}
