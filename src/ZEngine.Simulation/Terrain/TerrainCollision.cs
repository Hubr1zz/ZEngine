using System.Numerics;
using System.Runtime.InteropServices;
using JoltPhysicsSharp;

namespace ZEngine.Simulation;

/// <summary>Closest ray hit: point, face normal (pointing out of the surface the ray hit) and fraction of the ray length.</summary>
public readonly record struct SurfaceHit(Vector3 Point, Vector3 Normal, float Fraction);

/// <summary>Read-only terrain queries shared by the simulation and the animation layer.</summary>
public interface ISurfaceQuery
{
    /// <summary>First front-facing surface along <paramref name="origin"/> + t·<paramref name="delta"/>, t in [0, 1].</summary>
    bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit);

    /// <summary>Deepest overlap of a sphere with the surface: <paramref name="normal"/> is the direction to push the sphere out, <paramref name="depth"/> how far.</summary>
    bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth);
}

/// <summary>Solids that several threads can read at once, each through a query object of its own.</summary>
public interface IThreadedSurface
{
    /// <summary>A query object for another thread, answering exactly as the surface does. It must not outlive the surface.</summary>
    ISurfaceQuery CreateQuery();
}

public static class SurfaceQueryExtensions
{
    /// <summary>
    /// <see cref="ISurfaceQuery.SphereContact"/> that also recovers a sphere whose center already slipped behind a face
    /// (Jolt reports no contact then, and rays grazing a mesh edge within ~1e-6 m can miss, so a point can tunnel). When
    /// the plain test misses, a sphere lifted by <paramref name="lift"/> along <paramref name="up"/> and inflated by the
    /// same amount is tested; its depth minus the lift's share along the contact normal is the true depth for a plane.
    /// </summary>
    public static bool Pushout(this ISurfaceQuery surface, Vector3 center, float radius, Vector3 up, float lift, out Vector3 normal, out float depth)
    {
        if (surface.SphereContact(center, radius, out normal, out depth))
            return true;
        if (!surface.SphereContact(center + up * lift, radius + lift, out normal, out depth))
            return false;
        depth -= lift * (1f - Vector3.Dot(up, normal));
        return depth > 0f;
    }
}

/// <summary>
/// Jolt physics system holding the terrain, or the solids of one cell of a streamed world, as one static mesh body. Only queries are used (no dynamic bodies, no
/// <c>Update</c>), so it carries no simulation state: rebuilding it from the same <see cref="Terrain"/> gives identical
/// answers. One instance per <see cref="World"/>; Jolt worlds in one process are independent (S3 verification,
/// <c>docs/S3程序化动画.md</c>). Queries through this object use its own scratch buffers, so they belong to one thread;
/// <see cref="CreateQuery"/> gives more query objects over the same body for other threads, each answering exactly as
/// this one does. Queries skip Jolt's body locks (<c>NarrowPhaseQueryNoLock</c>): the one body is added in the
/// constructor and never changes, and with locks concurrent queries stopped scaling past about four threads.
/// </summary>
public sealed class TerrainCollision : ISurfaceQuery, IThreadedSurface, IDisposable
{
    private static readonly ObjectLayer _staticLayer = new(0);

    private readonly ObjectLayerPairFilterTable _pairFilter;
    private readonly BroadPhaseLayerInterfaceTable _broadPhaseLayers;
    private readonly ObjectVsBroadPhaseLayerFilterTable _objectVsBroadPhase;
    private readonly PhysicsSystem _system;
    private readonly Shape _meshShape;
    private readonly Body _body;
    private readonly SphereShape _unitSphere;
    private readonly Query _query;

    public TerrainCollision(Terrain terrain) : this(terrain.BuildMesh())
    {
    }

    /// <param name="mesh">Triangles, counter-clockwise seen from outside; at least one.</param>
    public TerrainCollision((Vector3[] Vertices, int[] Indices) mesh)
    {
        JoltRuntime.EnsureInitialized();
        var (vertices, indices) = mesh;
        var triangles = new IndexedTriangle[indices.Length / 3];
        for (var i = 0; i < triangles.Length; i++)
            triangles[i] = new IndexedTriangle(indices[i * 3], indices[i * 3 + 1], indices[i * 3 + 2], 0, 0);

        _pairFilter = new ObjectLayerPairFilterTable(1);
        _broadPhaseLayers = new BroadPhaseLayerInterfaceTable(1, 1);
        _broadPhaseLayers.MapObjectToBroadPhaseLayer(_staticLayer, new BroadPhaseLayer(0));
        _objectVsBroadPhase = new ObjectVsBroadPhaseLayerFilterTable(_broadPhaseLayers, 1, _pairFilter, 1);
        _system = new PhysicsSystem(new PhysicsSystemSettings { MaxBodies = 4, MaxBodyPairs = 4, MaxContactConstraints = 4, ObjectLayerPairFilter = _pairFilter, BroadPhaseLayerInterface = _broadPhaseLayers, ObjectVsBroadPhaseLayerFilter = _objectVsBroadPhase });
        using (var meshSettings = new MeshShapeSettings(vertices.AsSpan(), triangles.AsSpan()))
            _meshShape = meshSettings.Create();
        var position = Vector3.Zero;
        var rotation = Quaternion.Identity;
        using (var bodySettings = new BodyCreationSettings(_meshShape, position, rotation, MotionType.Static, _staticLayer))
            _body = _system.BodyInterface.CreateBody(bodySettings);
        _system.BodyInterface.AddBody(_body, Activation.DontActivate);
        _system.OptimizeBroadPhase();
        _unitSphere = new SphereShape(1f);
        _query = new Query(this);
    }

    /// <summary>A query object for another thread (see the class remarks). It must not outlive this collision.</summary>
    public ISurfaceQuery CreateQuery() => new Query(this);

    public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit) => _query.Raycast(origin, delta, out hit);

    public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth) => _query.SphereContact(center, radius, out normal, out depth);

    public void Dispose()
    {
        _unitSphere.Dispose();
        _system.Dispose();
        _meshShape.Dispose();
        _objectVsBroadPhase.Dispose();
        _broadPhaseLayers.Dispose();
        _pairFilter.Dispose();
    }

    // Queries go through Jolt's raw callback overloads with the result state on the stack. The wrapper's collection
    // overloads pin a managed collector per query, and that stopped scaling past about four threads (docs/S3程序化动画.md).
    private sealed unsafe class Query(TerrainCollision owner) : ISurfaceQuery
    {
        private readonly RayCastSettings _raySettings = new() { BackFaceModeTriangles = BackFaceMode.IgnoreBackFaces, BackFaceModeConvex = BackFaceMode.IgnoreBackFaces };
        private readonly CollideShapeSettings _collideSettings = new() { BackFaceMode = BackFaceMode.IgnoreBackFaces, ActiveEdgeMode = ActiveEdgeMode.CollideOnlyWithActive };

        public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit)
        {
            hit = default;
            var ray = new Ray(origin, delta);
            var state = new RayState();
            owner._system.NarrowPhaseQueryNoLock.CastRay(ray, _raySettings, &OnRayHit, (IntPtr)(&state), null!, null!, null!, null!);
            if (state.Hit == 0)
                return false;
            var point = origin + delta * state.Fraction;
            hit = new SurfaceHit(point, owner._body.GetWorldSpaceSurfaceNormal(new SubShapeID(state.SubShape), point), state.Fraction);
            return true;
        }

        public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth)
        {
            var scale = new Vector3(radius);
            var transform = Matrix4x4.CreateTranslation(center);
            var baseOffset = Vector3.Zero;
            var settings = _collideSettings;
            var state = new ContactState();
            owner._system.NarrowPhaseQueryNoLock.CollideShape(owner._unitSphere, scale, transform, settings, baseOffset, &OnContact, (IntPtr)(&state), null!, null!, null!, null!);
            normal = state.Normal;
            depth = state.Depth;
            return depth > 0f;
        }

        private struct RayState
        {
            public int Hit;
            public float Fraction;
            public uint SubShape;
        }

        private struct ContactState
        {
            public Vector3 Normal;
            public float Depth;
        }

        // Closest hit; ties keep the first in Jolt's (deterministic) order, as Jolt's closest-hit collector does. The
        // return value is the early-out fraction: hits farther than the best so far are skipped.
        [UnmanagedCallersOnly]
        private static float OnRayHit(IntPtr user, RayCastResult* result)
        {
            var state = (RayState*)user;
            if (state->Hit != 0 && !(result->Fraction < state->Fraction))
                return state->Fraction;
            state->Hit = 1;
            state->Fraction = result->Fraction;
            state->SubShape = result->subShapeID2;
            return state->Fraction;
        }

        // Deepest contact wins; ties keep the first in Jolt's order. Returns "no early out" so every contact is seen.
        [UnmanagedCallersOnly]
        private static float OnContact(IntPtr user, CollideShapeResult* result)
        {
            var state = (ContactState*)user;
            var axis = result->PenetrationAxis;
            var length = axis.Length();
            if (result->PenetrationDepth > state->Depth && length > 1e-12f)
            {
                state->Depth = result->PenetrationDepth;
                state->Normal = -axis / length;
            }
            return float.MaxValue;
        }
    }
}

/// <summary>Process-wide Jolt initialization (allocator, factory, type registry), done once on first use.</summary>
internal static class JoltRuntime
{
    private static readonly Lazy<bool> _initialized = new(() => Foundation.Init(false), LazyThreadSafetyMode.ExecutionAndPublication);

    public static void EnsureInitialized()
    {
        if (!_initialized.Value)
            throw new InvalidOperationException("Jolt Foundation.Init failed");
    }
}
