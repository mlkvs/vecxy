using System.Numerics;

namespace Vecxy.Rendering;

public sealed class Shader : IDisposable
{
    private readonly GraphicsDevice _device;
    private readonly Dictionary<string, int> _uniformLocations = new(StringComparer.Ordinal);
    private readonly Dictionary<int, UniformValue> _uniformValues = [];
    private readonly record struct UniformValue(int Kind, Vector4 Vector, int Integer = 0);

    private bool Changed(int location, UniformValue value)
    {
        if (location < 0) return false;
        if (_uniformValues.TryGetValue(location, out var previous) && previous == value) return false;
        _uniformValues[location] = value;
        return true;
    }

    private uint _program;
    private bool _disposed;

    public string Name { get; }
    internal object? LightingContext { get; set; }

    internal Shader(GraphicsDevice device, uint program, string name)
    {
        _device = device;
        _program = program;
        Name = name;
    }

    public void Bind()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _device.GL.UseProgram(_program);
    }

    public void Set(string name, int value)
    {
        var location = GetUniformLocation(name);
        if (Changed(location, new UniformValue(1, default, value)))
        {
            _device.GL.Uniform1(location, value);
        }
    }

    public void Set(string name, float value)
    {
        var location = GetUniformLocation(name);
        if (Changed(location, new UniformValue(2, new Vector4(value, 0, 0, 0))))
        {
            _device.GL.Uniform1(location, value);
        }
    }

    public void Set(string name, Vector2 value)
    {
        var location = GetUniformLocation(name);
        if (Changed(location, new UniformValue(3, new Vector4(value, 0, 0))))
        {
            _device.GL.Uniform2(location, value.X, value.Y);
        }
    }

    public void Set(string name, Vector3 value)
    {
        var location = GetUniformLocation(name);
        if (Changed(location, new UniformValue(4, new Vector4(value, 0))))
        {
            _device.GL.Uniform3(location, value.X, value.Y, value.Z);
        }
    }

    public void Set(string name, Vector4 value)
    {
        var location = GetUniformLocation(name);
        if (Changed(location, new UniformValue(5, value)))
        {
            _device.GL.Uniform4(location, value.X, value.Y, value.Z, value.W);
        }
    }

    public unsafe void Set(string name, Matrix4x4 value)
    {
        var location = GetUniformLocation(name);
        if (location >= 0)
        {
            // Matrix4x4 uses row-vector transforms while GLSL uses column
            // vectors. Its row-major memory is therefore already the
            // column-major representation GLSL needs.
            _device.GL.UniformMatrix4(
                location,
                1,
                false,
                (float*)&value);
        }
    }

    public unsafe void Set(string name, ReadOnlySpan<Matrix4x4> values)
    {
        if (values.Length == 0)
            return;

        var location = GetUniformLocation(name);
        if (location < 0)
            return;

        fixed (Matrix4x4* data = values)
        {
            _device.GL.UniformMatrix4(
                location,
                checked((uint)values.Length),
                false,
                (float*)data);
        }
    }

    private int GetUniformLocation(string name)
    {
        // Material/callback writes to engine lighting parameters invalidate the
        // camera packet, so those writes cannot leak into subsequent meshes.
        if (name.StartsWith("uPointLight", StringComparison.Ordinal) ||
            name.StartsWith("uSpotLight", StringComparison.Ordinal) ||
            name.StartsWith("uDirectionalLight", StringComparison.Ordinal) ||
            name.StartsWith("uFog", StringComparison.Ordinal) ||
            name is "uCameraPosition" or "uAmbientSkyColor" or "uAmbientGroundColor" or
                "uExposure" or "uSpecularStrength" or "uHeightFogEnabled") LightingContext = null;
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_uniformLocations.TryGetValue(name, out var location))
            return location;
        location = _device.GL.GetUniformLocation(_program, name);
        _uniformLocations.Add(name, location);
        return location;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_program != 0)
        {
            _device.GL.DeleteProgram(_program);
            _program = 0;
        }
        _uniformLocations.Clear();
        _uniformValues.Clear();
    }
}
