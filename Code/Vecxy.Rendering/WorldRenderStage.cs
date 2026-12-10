using System.Numerics;
using Vecxy.Scene;

namespace Vecxy.Rendering;

/// <summary>Scene-space drawing with the camera's depth buffer, before or after post processing.</summary>
public interface IRenderWorldStage
{
    void RegisterWorld(Action<RenderWorldContext> draw, bool afterPostProcessing = false);
    void UnregisterWorld(Action<RenderWorldContext> draw, bool afterPostProcessing = false);
    /// <summary>Collect alpha-composited world surfaces, sorted together with transparent meshes.</summary>
    void RegisterWorldSurfaces(Action<RenderWorldContext, ICollection<WorldRenderSurface>> collect);
    void UnregisterWorldSurfaces(Action<RenderWorldContext, ICollection<WorldRenderSurface>> collect);
}

/// <param name="Draw">Draw color when false, post-processing coverage when true.</param>
public readonly record struct WorldRenderSurface(Vector3 Center, bool IgnorePostProcessing, Action<bool> Draw);

public readonly record struct RenderWorldContext(
    SceneInstance Scene, Camera Camera, Matrix4x4 ViewProjection, int Width, int Height,
    bool AfterPostProcessing = false, bool PostProcessMask = false);
