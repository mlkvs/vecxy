using Vecxy.Assets;

namespace Vecxy.Rendering;

/// <summary>Camera lighting settings. Distances are in metres, exposure is in stops.</summary>
public sealed class RenderQualityConfig : IYamlConfig
{
    public bool Hdr { get; set; }
    public ToneMapper Tonemapping { get; set; } = ToneMapper.Aces;
    public float ExposureCompensation { get; set; }
    public SsaoSettings Ssao { get; set; } = new();
    public ShadowSettings Shadows { get; set; } = new();

    public void Validate()
    {
        if (!Enum.IsDefined(Tonemapping)) throw new InvalidDataException("Unknown tone mapper.");
        Check(ExposureCompensation, -10, 10, nameof(ExposureCompensation));
        if (Ssao is null || Shadows is null) throw new InvalidDataException("Rendering settings cannot be null.");
        Ssao.Validate();
        Shadows.Validate();
    }

    internal static void Check(float value, float min, float max, string name)
    {
        if (!float.IsFinite(value) || value < min || value > max)
            throw new InvalidDataException($"{name} must be finite and between {min} and {max}.");
    }
}

public enum ToneMapper { None, Exponential, Reinhard, Aces }

public sealed class SsaoSettings
{
    public bool Enabled { get; set; }
    public float Radius { get; set; } = .3f;
    public float Bias { get; set; } = .025f;
    public float Strength { get; set; } = .8f;
    public int Samples { get; set; } = 24;
    public float MaxDistance { get; set; } = 25f;
    public float BlurSharpness { get; set; } = 24f;

    public void Validate()
    {
        RenderQualityConfig.Check(Radius, .01f, 3, nameof(Radius));
        RenderQualityConfig.Check(Bias, 0, Radius, nameof(Bias));
        RenderQualityConfig.Check(Strength, 0, 3, nameof(Strength));
        RenderQualityConfig.Check(Samples, 8, 64, nameof(Samples));
        RenderQualityConfig.Check(MaxDistance, 1, 200, nameof(MaxDistance));
        RenderQualityConfig.Check(BlurSharpness, 1, 200, nameof(BlurSharpness));
    }
}

public sealed class ShadowSettings
{
    public bool Enabled { get; set; }
    public int Resolution { get; set; } = 1024;
    // Each point light consumes six maps. Budget counts lights, not maps.
    public int MaxLights { get; set; } = 4;
    public float Distance { get; set; } = 30f;
    public float Softness { get; set; } = 2f;
    public float Bias { get; set; } = .0008f;
    public float NormalBias { get; set; } = .015f;

    public void Validate()
    {
        if (Resolution is < 128 or > 2048 || (Resolution & (Resolution - 1)) != 0)
            throw new InvalidDataException("Shadow resolution must be a power of two from 128 to 2048.");
        RenderQualityConfig.Check(MaxLights, 1, 20, nameof(MaxLights));
        RenderQualityConfig.Check(Distance, 2, 200, nameof(Distance));
        RenderQualityConfig.Check(Softness, 0, 6, nameof(Softness));
        RenderQualityConfig.Check(Bias, 0, .05f, nameof(Bias));
        RenderQualityConfig.Check(NormalBias, 0, .2f, nameof(NormalBias));
    }
}
