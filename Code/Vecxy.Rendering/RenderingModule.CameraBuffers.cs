namespace Vecxy.Rendering;

public sealed partial class RenderingModule
{
    // Keep offscreen cameras from resizing the main camera's GPU storage every frame.
    private readonly Dictionary<Camera, CameraBuffers> _cameraBuffers = [];

    private readonly record struct CameraBuffers(
        SceneRenderTarget? Scene, SceneRenderTarget? PostA, SceneRenderTarget? PostB,
        SceneRenderTarget? WorldPostMask, bool WorldPostMaskActive,
        SceneRenderTarget? Depth, SceneRenderTarget? AoRaw, SceneRenderTarget? AoBlur, SceneRenderTarget? AoFinal,
        DepthHistory? History, uint ShadowFramebuffer, uint ShadowTexture, int ShadowResolution, int ShadowLayers, ShadowCache? ShadowCache);

    private CameraBuffers CaptureCameraBuffers() => new(_sceneTarget, _postProcessTargetA, _postProcessTargetB,
        _worldPostMask, _worldPostMaskActive, _lightingDepth, _aoRaw, _aoBlur, _aoFinal, _depthHistory, _shadowFramebuffer, _shadowTexture, _shadowResolution, _shadowLayers, _shadowCache);

    private void RestoreCameraBuffers(CameraBuffers buffers)
    {
        _depthHistory = buffers.History;
        _shadowCache = buffers.ShadowCache;
        (_worldPostMask, _worldPostMaskActive) = (buffers.WorldPostMask, buffers.WorldPostMaskActive);
        (_sceneTarget, _postProcessTargetA, _postProcessTargetB) = (buffers.Scene, buffers.PostA, buffers.PostB);
        (_lightingDepth, _aoRaw, _aoBlur, _aoFinal) = (buffers.Depth, buffers.AoRaw, buffers.AoBlur, buffers.AoFinal);
        (_shadowFramebuffer, _shadowTexture, _shadowResolution, _shadowLayers) =
            (buffers.ShadowFramebuffer, buffers.ShadowTexture, buffers.ShadowResolution, buffers.ShadowLayers);
    }

    private void DisposeCameraBuffers(CameraBuffers buffers)
    {
        buffers.ShadowCache?.Dispose(device);
        buffers.Scene?.Dispose(); buffers.PostA?.Dispose(); buffers.PostB?.Dispose();
        buffers.WorldPostMask?.Dispose();
        buffers.Depth?.Dispose(); buffers.AoRaw?.Dispose(); buffers.AoBlur?.Dispose(); buffers.AoFinal?.Dispose();
        if (buffers.ShadowTexture != 0) device.GL.DeleteTexture(buffers.ShadowTexture);
        if (buffers.ShadowFramebuffer != 0) device.GL.DeleteFramebuffer(buffers.ShadowFramebuffer);
    }
}
