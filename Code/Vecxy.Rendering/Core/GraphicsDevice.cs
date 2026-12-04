using Vecxy.Kernel;
using Silk.NET.OpenGL;

namespace Vecxy.Rendering;

public sealed class GraphicsDevice : IDisposable
{
    public GL GL { get; }
    internal bool CubeMapArrays { get; }

    public GraphicsDevice(IWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);

        window.MakeCurrent();
        GL = GL.GetApi(window.GetProcAddress);
#if !ANDROID
        var extensions = Environment.GetEnvironmentVariable("VECXY_POINT_CUBE_ARRAY") == "0" ? 0 : GL.GetInteger(GetPName.NumExtensions);
        for (uint i = 0; i < extensions; i++)
            if (GL.GetStringS(StringName.Extensions, i) == "GL_ARB_texture_cube_map_array")
            { CubeMapArrays = true; break; }
#endif
    }

    public void Dispose()
    {
        GL.Dispose();
    }
}
