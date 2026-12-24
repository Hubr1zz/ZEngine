using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ZEngine.Render;

/// <summary>WGSL <c>GrassSheet</c> (sheet_common.wgsl). Everything is in the sheet's space: x, y, -z of the world.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GrassSheetUniforms
{
    public Matrix4x4 ViewProj;
    public Vector3 Camera;
    public float GroundY;
    public Vector3 ToLight;
    public float Time;
    public Vector4 Bounds;
    public Vector4 Field;
    public Vector4 Sunlit;
    public Vector4 Gold;
    public Vector4 SkyHorizon;
    public Vector4 SkyZenith;
    public Vector4 SkyGround;
    public Vector4 Daylight;
    public Vector4 Relief;
    public Vector2 FloorCenter;
    public Vector2 CullMargin;
    public Vector2 CloudOffset;
    public int MinCellX;
    public int MinCellZ;
    public uint Resolution;
    public uint GustCount;
    public uint NearCapacity;
    public uint FarCapacity;
    public float PixelScale;
    public uint DebugView;
    public uint FloorRings;
    public uint ReliefRings;
    public GrassSheetParams Params;
    // The arrays start at a multiple of 16 bytes: one float while the number of parameters is 4n + 3.
    private readonly float _pad;
    public GustVectors GustShapes;
    public GustVectors GustMotions;
}

/// <summary>One vec4 per gust (<see cref="GrassSheetGusts"/>).</summary>
[InlineArray(GrassSheetSettings.MaxGusts)]
public struct GustVectors
{
    private Vector4 _element;
}
