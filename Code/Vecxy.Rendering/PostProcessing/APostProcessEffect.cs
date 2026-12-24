using Vecxy.Assets;

namespace Vecxy.Rendering;

public abstract class APostProcessEffect : IDisposable
{
    private AssetRef<ShaderAsset>? _shaderAsset;
    private bool _disposed;

    public abstract string Name { get; }
    public abstract string ShaderPath { get; }
    public abstract bool Enabled { get; }
    public abstract int Order { get; }
    public virtual bool PreserveWorldSurfaces => true;
    public virtual bool RequiresSceneDepth => false;
    public abstract void Apply(Shader shader, in PostProcessContext context);
    public virtual object? InspectorSettings => null;
    public virtual string? InspectorSourcePath => null;
    public virtual int InspectorVersion => -1;
    public virtual Exception? InspectorError => null;

    internal AssetRef<ShaderAsset> GetShaderAsset(IAssetsManager assets)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(assets);

        return _shaderAsset ??= assets.Load<ShaderAsset>(ShaderPath);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _shaderAsset?.Dispose();
        _shaderAsset = null;
        DisposeCore();
    }

    protected virtual void DisposeCore()
    {
    }
}

public abstract class APostProcessEffect<TConfig> : APostProcessEffect where TConfig : APostProcessConfig
{
    private readonly TConfig _defaults;
    private ConfigRef<TConfig>? _config;
    private TConfig? _settingsOverride;

    protected APostProcessEffect(TConfig defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        _defaults = defaults;
    }

    public void SetConfig(ConfigRef<TConfig>? config)
    {
        _config?.Dispose();
        _config = config;
    }

    /// <summary>Use mutable runtime settings for live tools, taking precedence over the asset config.</summary>
    public void SetSettings(TConfig settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        _settingsOverride = settings;
    }

    /// <summary>Return to the asset config (or built-in defaults).</summary>
    public void ClearSettingsOverride() => _settingsOverride = null;

    protected ConfigRef<TConfig>? Config => _config;

    protected TConfig Settings => _settingsOverride ?? (
        _config is not null && _config.TryGetValue(out var value)
            ? value!
            : _defaults);

    public override object? InspectorSettings => Settings;

    public override string? InspectorSourcePath => _settingsOverride is null ? _config?.Path : null;

    public override int InspectorVersion => _settingsOverride is null ? _config?.Version ?? -1 : -1;

    public override Exception? InspectorError => _settingsOverride is null ? _config?.LastError : null;

    public override bool Enabled => Settings.Enabled;

    public override int Order => Settings.Order;

    protected override void DisposeCore()
    {
        _config?.Dispose();
        _config = null;
    }
}
