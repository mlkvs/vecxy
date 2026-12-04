using System.Numerics;
using Silk.NET.OpenGL;

namespace Vecxy.Rendering;

public sealed partial class RenderingModule
{
    private ShadowCache? _shadowCache;
    private readonly bool _forceShadowRedraw = Environment.GetEnvironmentVariable("VECXY_SHADOW_CACHE") == "0";

    private sealed class ShadowLayer
    {
        public bool Valid;
        public ulong DepthRevision;
        public Matrix4x4 Matrix;
        public int ShaderVersion;
        public ulong SceneRevision;
        public readonly List<DepthCaster> VisibleStatic = [];
        public readonly List<ulong> Static = [], Animated = [];
    }

    private sealed class ShadowCache
    {
        public uint Framebuffer, Texture;
        public PointShadowTextures? Points;
        public readonly List<ShadowLayer> Layers = [];

        public unsafe void Create(GraphicsDevice device, int resolution, int layers)
        {
            var gl = device.GL;
            Framebuffer = gl.GenFramebuffer(); Texture = gl.GenTexture();
            gl.ActiveTexture(TextureUnit.Texture15);
            gl.BindTexture(TextureTarget.Texture2DArray, Texture);
            gl.TexImage3D(TextureTarget.Texture2DArray, 0, InternalFormat.DepthComponent24,
                (uint)resolution, (uint)resolution, (uint)layers, 0, PixelFormat.DepthComponent, PixelType.UnsignedInt, null);
            gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, Framebuffer);
            gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, Texture, 0, 0);
            gl.DrawBuffer(DrawBufferMode.None); gl.ReadBuffer(ReadBufferMode.None);
            if (gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete)
                throw new InvalidOperationException("Static shadow framebuffer is incomplete.");
            for (var i = 0; i < layers; i++) Layers.Add(new ShadowLayer());
        }

        public void Dispose(GraphicsDevice device)
        {
            Points?.Dispose(device);
            if (Framebuffer != 0) device.GL.DeleteFramebuffer(Framebuffer);
            if (Texture != 0) device.GL.DeleteTexture(Texture);
            Framebuffer = Texture = 0;
            Layers.Clear();
        }
    }

    private static bool SameCasters(List<ulong> previous, List<DepthCaster> current)
    {
        if (previous.Count != current.Count) return false;
        for (var i = 0; i < current.Count; i++)
            if (previous[i] != current[i].Revision) return false;
        return true;
    }

    private static void RememberCasters(List<ulong> previous, List<DepthCaster> current)
    {
        previous.Clear();
        foreach (var caster in current) previous.Add(caster.Revision);
    }

    private void UpdateShadowLayer(int layerIndex, Shader shader)
    {
        var matrix = _shadowMaps[layerIndex].Matrix;
        var cache = _shadowCache!;
        var layer = cache.Layers[layerIndex];
        var matrixChanged = !layer.Valid || layer.Matrix != matrix;
        if (matrixChanged || layer.SceneRevision != _staticSceneRevision)
        {
            layer.VisibleStatic.Clear();
            foreach (var caster in _staticDepthCasters)
                if (IntersectsLightFrustum(caster.Renderer, caster.Model, matrix)) layer.VisibleStatic.Add(caster);
            layer.SceneRevision = _staticSceneRevision;
        }
        var invalidate = _forceShadowRedraw || matrixChanged || layer.ShaderVersion != _depthSource!.Version;
        var staticChanged = invalidate || !SameCasters(layer.Static, layer.VisibleStatic);
        var animatedChanged = invalidate || !SameCasters(layer.Animated, _animatedDepthCasters);
        if (!staticChanged && !animatedChanged) return;

        var gl = device.GL;
        if (staticChanged)
        {
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, cache.Framebuffer);
            gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, cache.Texture, 0, layerIndex);
            gl.Clear(ClearBufferMask.DepthBufferBit);
            DrawDepthCasters(layer.VisibleStatic, matrix, shader);
            RememberCasters(layer.Static, layer.VisibleStatic);
        }
        // Restore static depth before dynamic casters, so moving objects leave no stale silhouettes.
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, cache.Framebuffer);
        gl.FramebufferTextureLayer(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.DepthAttachment, cache.Texture, 0, layerIndex);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _shadowFramebuffer);
        gl.FramebufferTextureLayer(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.DepthAttachment, _shadowTexture, 0, layerIndex);
        gl.BlitFramebuffer(0, 0, _shadowResolution, _shadowResolution, 0, 0, _shadowResolution, _shadowResolution,
            ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _shadowFramebuffer);
        DrawDepthCasters(_animatedDepthCasters, matrix, shader);
        RememberCasters(layer.Animated, _animatedDepthCasters);
        layer.DepthRevision = ++_shadowDataRevision;
        layer.Matrix = matrix; layer.ShaderVersion = _depthSource!.Version; layer.Valid = true;
    }
}
