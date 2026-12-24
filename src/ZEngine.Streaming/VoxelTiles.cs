using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>Loads the tiles of a <see cref="GiWindow"/> once the voxels of the world are there (<see cref="WorldVoxels"/>).</summary>
internal sealed class VoxelTiles(WorldVoxels voxels, LoadQueue queue) : BoxTiles(voxels.Window, queue, () => new VoxelJob(voxels))
{
    private sealed class VoxelJob(WorldVoxels voxels) : Job
    {
        public readonly VoxelTop Top = new();

        protected override void Load() => voxels.Fill(Tile, Top);
    }

    /// <param name="waitForVoxels">Derives missing voxels here and now; otherwise the window stays empty until they are there.</param>
    public void Update(StreamedGeometry target, Vector3 camera, bool wait, bool waitForVoxels)
    {
        if (!voxels.IsReady(waitForVoxels))
            return;
        voxels.Window.Step(camera, waitForVoxels);
        Update(target, camera, wait);
    }

    // Only the probes know when it may move (StreamedProbes).
    protected override void Follow(Vector3 camera)
    {
    }

    protected override void Place(StreamedGeometry target, Job job)
    {
        target.WriteVoxelTile(job.Tile, ((VoxelJob)job).Top);
        voxels.Window.MarkLoaded(job.Tile);
    }
}
