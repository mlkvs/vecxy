using System.Numerics;
using Vecxy.Scene;

namespace Vecxy.Rendering;

/// <summary>Vertical offset in metres, fading to zero at Radius around a world-space point.</summary>
public readonly record struct RadialDisplacement(Vector3 Center, float Radius, float Offset);

public class MeshRenderer : AComponent, ILocalBoundsProvider
{
    private Mesh? _mesh;
    private Material? _material;

    public ERenderPhase Phase { get; set; } =
        ERenderPhase.Opaque;
    /// <summary>Opt in for custom shaders whose vertices and cutouts match LightingDepth.</summary>
    public bool MatchesDepthPass { get; set; }
    internal bool UsesStandardGeometry => MatchesDepthPass || Material.ShaderSource.Metadata.Path == "Shaders/Lit.glsl";
    public bool IntersectsFrustum(Matrix4x4 viewProjection) =>
        RenderingModule.IntersectsLightFrustum(this, Transform.WorldMatrix, viewProjection);

    public bool ReceiveDecals { get; set; } = true;

    public RadialDisplacement Displacement { get; set; }

    public bool IsConfigured =>
        _mesh is not null &&
        _material is not null;

    public Mesh Mesh =>
        _mesh ??
        throw new InvalidOperationException(
            "MeshRenderer has no mesh.");

    public Material Material =>
        _material ??
        throw new InvalidOperationException(
            "MeshRenderer has no material.");

    public Vector3 LocalBoundsMin => Mesh.BoundsMin;

    public Vector3 LocalBoundsMax => Mesh.BoundsMax;

    public Vector3 LocalBoundsSize => Mesh.BoundsSize;

    public Vector3 LocalBoundsCenter => Mesh.BoundsCenter;

    public void SetMesh(
        Mesh mesh,
        Material material)
    {
        ObjectDisposedException.ThrowIf(IsDestroyed, this);
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(material);

        _material?.Dispose();
        _mesh = mesh;
        _material = material;
    }

    public void SetMesh(Mesh mesh)
    {
        ObjectDisposedException.ThrowIf(IsDestroyed, this);
        ArgumentNullException.ThrowIfNull(mesh);

        _mesh = mesh;
    }

    public void SetMaterial(Material material)
    {
        ObjectDisposedException.ThrowIf(IsDestroyed, this);
        ArgumentNullException.ThrowIfNull(material);

        _material?.Dispose();
        _material = material;
    }

    public override void OnDestroy()
    {
        _material?.Dispose();
        _mesh = null;
        _material = null;
    }
}
