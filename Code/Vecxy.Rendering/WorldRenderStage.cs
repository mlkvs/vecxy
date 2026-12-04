using System.Numerics;
using Vecxy.Scene;

namespace Vecxy.Rendering;

/// <summary>Scene-space drawing with the camera's depth buffer, before or after post processing.</summary>
public interface IRenderWorldStage
{
    void RegisterWorld(Action<RenderWorldContext> draw, bool afterPostProcessing = false);
    void UnregisterWorld(Action<RenderWorldContext> draw, bool afterPostProcessing = false);
}

public readonly record struct RenderWorldContext(
    SceneInstance Scene, Camera Camera, Matrix4x4 ViewProjection, int Width, int Height, bool AfterPostProcessing = false);
