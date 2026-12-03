using System.ComponentModel.DataAnnotations;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using YamlDotNet.RepresentationModel;
using Vecxy.Diagnostics;

namespace Vecxy.Assets;

public interface IYamlConfig
{
    void Validate() { }
}

public interface IConfigProvider
{
    ConfigRef<T> LoadConfig<T>(string path) where T : class, IYamlConfig;
    ConfigRef<T> LoadConfig<T>(ConfigHandle handle) where T : class, IYamlConfig;
    IReadOnlyList<IConfigRef> GetLoadedConfigs();
    void SaveConfig(IConfigRef config, object value);
}

/// <summary>Editing operations shared by debug tools. SaveConfig remains the only persistence entry point.</summary>
public interface IConfigEditor
{
    object CreateSnapshot(IConfigRef config);
    string GetSavePath(IConfigRef config);
    void PreviewConfig(IConfigRef config, object value);
    void RevertConfig(IConfigRef config);
}

internal interface IEditableConfigRef
{
    void SetPreview(object? value);
}

public interface IObservableConfig<T> where T : class, IYamlConfig
{
    event Action<T>? Changed;
    string Path { get; }
    int Version { get; }
    Exception? LastError { get; }
    T Value { get; }
    bool TryGetValue(out T? value);
}

public interface IConfigRef
{
    string Path { get; }
    Type ValueType { get; }
    int Version { get; }
    Exception? LastError { get; }
    bool TryGetUntypedValue(out object? value);
    void NotifySourceChanged();
}

public sealed class ConfigRef<T> : IDisposable, IConfigRef, IEditableConfigRef, IObservableConfig<T> where T : class, IYamlConfig
{
    private readonly AssetRef<TextAsset> _source;
    private readonly Func<IReadOnlyList<string>> _readSourceLayers;
    private readonly Action<IConfigRef> _onDisposed;
    private T? _cachedValue;
    private T? _preview;
    private int _observedVersion;
    private Exception? _lastError;
    private bool _disposed;

    internal ConfigRef(
        AssetRef<TextAsset> source,
        Func<IReadOnlyList<string>> readSourceLayers,
        Action<IConfigRef> onDisposed)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(readSourceLayers);
        ArgumentNullException.ThrowIfNull(onDisposed);
        _source = source.Acquire();
        _readSourceLayers = readSourceLayers;
        _onDisposed = onDisposed;
    }

    public string Path => _source.Metadata.Path;
    public Type ValueType => typeof(T);
    public int Version => _source.Version;
    public Exception? LastError => _lastError;
    public event Action<T>? Changed;

    public T Value
    {
        get
        {
            ThrowIfDisposed();
            Refresh();

            return _preview ?? _cachedValue
                   ?? throw new InvalidOperationException(
                       $"Config '{Path}' has no valid value.",
                       _lastError);
        }
    }

    public bool TryGetValue(out T? value)
    {
        ThrowIfDisposed();
        Refresh();
        value = _preview ?? _cachedValue;
        return value is not null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _onDisposed(this);
        _source.Dispose();
        _cachedValue = null;
        _lastError = null;
    }

    public void NotifySourceChanged()
    {
        ThrowIfDisposed();
        Refresh(notify: true);
    }

    public bool TryGetUntypedValue(out object? value)
    {
        var ok = TryGetValue(out var typed);
        value = typed;
        return ok;
    }

    void IEditableConfigRef.SetPreview(object? value)
    {
        ThrowIfDisposed();
        Refresh();
        _preview = (T?)value;
        Changed?.Invoke(_preview ?? _cachedValue!);
    }

    private void Refresh()
    {
        Refresh(notify: false);
    }

    private void Refresh(bool notify)
    {
        if (_observedVersion == _source.Version)
            return;

        try
        {
            var value = YamlConfigSerializer.DeserializeLayers<T>(
                _readSourceLayers(),
                Path);
            _cachedValue = value;
            _preview = null;
            _lastError = null;

            if (notify)
                Changed?.Invoke(value);
        }
        catch (Exception exception)
        {
            _lastError = exception;

            if (_cachedValue is not null)
            {
                Logger.Error(
                    exception,
                    $"Config reload failed, keeping previous value: {Path}");
            }
        }
        finally
        {
            _observedVersion = _source.Version;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}

internal static class YamlConfigSerializer
{
    private static readonly IDeserializer Deserializer =
        new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();

    public static object Clone(object value, ISerializer serializer) =>
        Deserializer.Deserialize(serializer.Serialize(value), value.GetType())
        ?? throw new InvalidDataException("Cannot clone an empty config.");

    public static T Deserialize<T>(
        string source,
        string path)
        where T : class, IYamlConfig
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var value = Deserializer.Deserialize<T>(source)
                    ?? throw new InvalidDataException(
                        $"Config is empty: {path}");

        try
        {
            value.Validate();
        }
        catch (Exception e)
        {
            throw new ValidationException($"Config '{path}' no validate!", e);
        }
       
        return value;
    }

    public static T DeserializeLayers<T>(
        IReadOnlyList<string> sources,
        string path)
        where T : class, IYamlConfig
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
            throw new FileNotFoundException($"Config has no source files: {path}");
        if (sources.Count == 1)
            return Deserialize<T>(sources[0], path);

        YamlNode? merged = null;
        for (var index = sources.Count - 1; index >= 0; index--)
        {
            var stream = new YamlStream();
            using var reader = new StringReader(sources[index]);
            stream.Load(reader);
            var root = stream.Documents.FirstOrDefault()?.RootNode
                       ?? throw new InvalidDataException($"Config is empty: {path}");
            merged = merged is null ? root : MergeNodes(merged, root);
        }

        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(merged!)).Save(writer, assignAnchors: false);
        return Deserialize<T>(writer.ToString(), path);
    }

    private static YamlNode MergeNodes(YamlNode defaults, YamlNode overrides)
    {
        if (defaults is not YamlMappingNode defaultMap ||
            overrides is not YamlMappingNode overrideMap)
        {
            return overrides;
        }

        foreach (var (key, overrideValue) in overrideMap.Children)
        {
            defaultMap.Children[key] = defaultMap.Children.TryGetValue(key, out var defaultValue)
                ? MergeNodes(defaultValue, overrideValue)
                : overrideValue;
        }

        return defaultMap;
    }
}
