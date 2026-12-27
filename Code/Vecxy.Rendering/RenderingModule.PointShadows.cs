using Silk.NET.OpenGL;

namespace Vecxy.Rendering;

public sealed partial class RenderingModule
{
    private readonly bool _nativePointShadows = Environment.GetEnvironmentVariable("VECXY_POINT_SHADOW_REFERENCE") != "1";
    private readonly int[] _pointShadowSlots = new int[MaxPointLights];
    private ulong _shadowDataRevision;

    private sealed class PointShadowTextures
    {
        public readonly uint[] Textures = new uint[4];
        public readonly ulong[] FaceVersions = new ulong[6 * MaxPointLights];
        public uint Framebuffer, ArrayTexture;
        private bool _filtered;

        public unsafe void Create(GraphicsDevice device, int resolution, int layers)
        {
            var gl = device.GL;
            Framebuffer = gl.GenFramebuffer();
            gl.ActiveTexture(TextureUnit.Texture9);
            if (device.CubeMapArrays)
            {
                // Point lights use six consecutive layers each. Size this with the depth cache.
                uint faces = (uint)Math.Clamp(layers / 6, 1, MaxPointLights) * 6;
                ArrayTexture = gl.GenTexture();
                gl.BindTexture(TextureTarget.TextureCubeMapArray, ArrayTexture);
                gl.TexImage3D(TextureTarget.TextureCubeMapArray, 0, InternalFormat.DepthComponent24,
                    (uint)resolution, (uint)resolution, faces, 0, PixelFormat.DepthComponent, PixelType.UnsignedInt, null);
                Configure(gl, TextureTarget.TextureCubeMapArray);
            }
            else
            {
            for (var slot = 0; slot < Textures.Length; slot++)
            {
                var texture = Textures[slot] = gl.GenTexture();
                gl.BindTexture(TextureTarget.TextureCubeMap, texture);
                for (var face = 0; face < 6; face++)
                    gl.TexImage2D((TextureTarget)((uint)TextureTarget.TextureCubeMapPositiveX + face), 0,
                        InternalFormat.DepthComponent24, (uint)resolution, (uint)resolution, 0,
                        PixelFormat.DepthComponent, PixelType.UnsignedInt, null);
                gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureCompareMode, (int)GLEnum.CompareRefToTexture);
                gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureCompareFunc, (int)GLEnum.Lequal);
                gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
                gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
            }
            }
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, Framebuffer);
            if (ArrayTexture != 0)
                gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, ArrayTexture, 0, 0);
            else
                gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
                    TextureTarget.TextureCubeMapPositiveX, Textures[0], 0);
            gl.DrawBuffer(DrawBufferMode.None); gl.ReadBuffer(ReadBufferMode.None);
            if (gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete)
                throw new InvalidOperationException("Point shadow framebuffer is incomplete.");
        }

        private static void Configure(GL gl, TextureTarget target)
        {
            gl.TexParameter(target, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            gl.TexParameter(target, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            gl.TexParameter(target, TextureParameterName.TextureCompareMode, (int)GLEnum.CompareRefToTexture);
            gl.TexParameter(target, TextureParameterName.TextureCompareFunc, (int)GLEnum.Lequal);
            gl.TexParameter(target, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            gl.TexParameter(target, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            gl.TexParameter(target, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
        }

        public void SetFilter(GraphicsDevice device, bool filtered)
        {
            if (_filtered == filtered) return;
            var gl = device.GL;
            gl.ActiveTexture(TextureUnit.Texture9);
            var target = ArrayTexture != 0 ? TextureTarget.TextureCubeMapArray : TextureTarget.TextureCubeMap;
            foreach (var texture in ArrayTexture != 0 ? new[] { ArrayTexture } : Textures)
            {
                gl.BindTexture(target, texture);
                gl.TexParameter(target, TextureParameterName.TextureMinFilter,
                    filtered ? (int)TextureMinFilter.Linear : (int)TextureMinFilter.Nearest);
                gl.TexParameter(target, TextureParameterName.TextureMagFilter,
                    filtered ? (int)TextureMagFilter.Linear : (int)TextureMagFilter.Nearest);
            }
#if !ANDROID
            gl.Enable(EnableCap.TextureCubeMapSeamless);
#endif
            _filtered = filtered;
        }

        public void Dispose(GraphicsDevice device)
        {
            if (ArrayTexture != 0) device.GL.DeleteTexture(ArrayTexture);
            foreach (var texture in Textures) if (texture != 0) device.GL.DeleteTexture(texture);
            if (Framebuffer != 0) device.GL.DeleteFramebuffer(Framebuffer);
        }
    }

    private void SyncPointShadowFace(int layerIndex)
    {
        if (!_nativePointShadows) return;
        var map = _shadowMaps[layerIndex];
        if (map.Type != 1) return;
        var slot = _pointShadowSlots[map.Light];
        var points = _shadowCache!.Points!;
        // Without cube arrays only four samplers fit. Other lights use the original depth layers.
        if (points.ArrayTexture == 0 && slot >= points.Textures.Length) return;
        var version = _shadowCache.Layers[layerIndex].DepthRevision;
        var faceIndex = slot * 6 + map.Face;
        if (points.FaceVersions[faceIndex] == version) return;
        var gl = device.GL;
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _shadowFramebuffer);
        gl.FramebufferTextureLayer(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.DepthAttachment, _shadowTexture, 0, layerIndex);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, points.Framebuffer);
        if (points.ArrayTexture != 0)
            gl.FramebufferTextureLayer(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.DepthAttachment, points.ArrayTexture, 0, faceIndex);
        else
            gl.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.DepthAttachment,
                (TextureTarget)((uint)TextureTarget.TextureCubeMapPositiveX + map.Face), points.Textures[slot], 0);
        gl.BlitFramebuffer(0, 0, _shadowResolution, _shadowResolution, 0, 0, _shadowResolution, _shadowResolution,
            ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);
        points.FaceVersions[faceIndex] = version;
    }

    private void BindPointShadows()
    {
        if (!_nativePointShadows) return;
        var gl = device.GL;
        var points = _shadowCache!.Points!;
        if (points.ArrayTexture != 0)
        {
            gl.ActiveTexture(TextureUnit.Texture9);
            gl.BindSampler(9, 0);
            gl.BindTexture(TextureTarget.TextureCubeMapArray, points.ArrayTexture);
            return;
        }
        for (var i = 0; i < points.Textures.Length; i++)
        {
            gl.ActiveTexture((TextureUnit)((uint)TextureUnit.Texture9 + i));
            gl.BindSampler((uint)(9 + i), 0);
            gl.BindTexture(TextureTarget.TextureCubeMap, points.Textures[i]);
        }
    }
}
