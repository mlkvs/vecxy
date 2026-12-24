using System.Numerics;
using Autofac;
using Vecxy.Assets;
using Vecxy.Kernel;

namespace Vecxy.Audio;

public readonly record struct SpatialSound(
    Vector3 Position, float MinDistance = 1f, float MaxDistance = 100f,
    float Volume = 1f, float Occlusion = 0f, float LowPassHz = 0f);

public readonly record struct AudioRange(uint StartMilliseconds, uint EndMilliseconds);

public interface IAudioPlayback : IDisposable
{
    bool IsPlaying { get; }
    void SetMix(float volume, float lowPassHz);
}

public enum AudioBus { Scene, Secondary, Unfiltered }

public interface IAudioManager
{
    void Preload(string assetPath, bool loop = false);
    void Preload(SoundHandle asset, bool loop = false);
    void Play(string assetPath, bool loop = false, float volume = 1.0f);
    void Play(SoundHandle asset, bool loop = false, float volume = 1.0f);
    void PlayAt(SoundHandle asset, SpatialSound source, bool loop = false);
    void PrepareStream(SoundHandle asset);
    /// <summary>Starts an independent spatial stream. Dispose its handle to stop it early.</summary>
    IAudioPlayback? PlayStreamAt(SoundHandle asset, SpatialSound source, bool loop = false, AudioRange? range = null);
    /// <summary>Independent non-spatial stream, owned by its handle rather than an asset path.</summary>
    IAudioPlayback? PlayStream(SoundHandle asset, bool loop = false, float volume = 1f, AudioRange? range = null, AudioBus bus = AudioBus.Scene);
    /// <summary>Desktop scene bus. A low-pass gain of one bypasses FMOD filtering.</summary>
    void SetSceneMix(AudioBus bus, float volume, float lowPassGain = 1, float pitch = 1);
    void SetListener(Vector3 position, Vector3 forward, Vector3 up);
    void Stop(string assetPath, bool loop = false);
    void Stop(SoundHandle asset, bool loop = false);
    void Pause(string assetPath, bool loop = false);
    void Pause(SoundHandle asset, bool loop = false);
    void Resume(string assetPath, bool loop = false);
    void Resume(SoundHandle asset, bool loop = false);
}

public sealed class AudioModule(IAssetsManager assets) : IModule, IModule.IUpdatable, IAudioManager
{
    public sealed class Definition : AModuleDefinition<AudioModule>
    {
        protected override IReadOnlyList<Type> Exports => [typeof(IAudioManager)];

        protected override void RegisterModule(ContainerBuilder builder)
        {
            builder.RegisterType<AudioModule>().AsSelf().SingleInstance();
        }
    }

#if ANDROID
    private sealed class AndroidPlayback(global::Android.Media.MediaPlayer player, SpatialSound source, AudioRange? range, bool spatial = true)
        : IAudioPlayback
    {
        private global::Android.Media.Audiofx.Equalizer? _equalizer;
        private float _volume = source.Volume;
        private float _filterHz = source.LowPassHz;
        private float _appliedFilterHz;
        private volatile bool _seeking;
        private volatile bool _finished;
        private bool _disposed;

        public bool IsPlaying => !_finished && !_disposed &&
            (_seeking || range is not { } segment || (uint)player.CurrentPosition < segment.EndMilliseconds);

        public void Start(Vector3 listenerPosition, Vector3 listenerRight)
        {
            if (_filterHz > 0)
                EnableFilter();
            ApplyMix(listenerPosition, listenerRight);

            player.Completion += OnCompletion;
            if (range is { StartMilliseconds: > 0 } segment)
            {
                _seeking = true;
                player.SeekComplete += OnSeekComplete;
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    player.SeekTo(segment.StartMilliseconds, global::Android.Media.MediaPlayerSeekMode.Closest);
                else
                    player.SeekTo((int)segment.StartMilliseconds);
            }
            else
                player.Start();
        }

        public void SetMix(float volume, float lowPassHz)
        {
            _volume = Math.Clamp(volume, 0f, 1f);
            _filterHz = Math.Clamp(lowPassHz, 20f, 22000f);
        }

        public void ApplyMix(Vector3 listenerPosition, Vector3 listenerRight)
        {
            if (spatial) ApplyAndroidSpatialMix(player, source with { Volume = _volume }, listenerPosition, listenerRight);
            else player.SetVolume(_volume, _volume);
            if (_equalizer is not { } eq || MathF.Abs(_filterHz - _appliedFilterHz) < 20f)
                return;

            try
            {
                if (eq.GetBandLevelRange() is not [var minimum, _])
                    return;
                for (short band = 0; band < eq.NumberOfBands; band++)
                {
                    var octaves = MathF.Log2(eq.GetCenterFreq(band) / (1000f * _filterHz));
                    var gain = (short)Math.Clamp(-1200f * octaves, minimum, 0f);
                    if (eq.GetBandLevel(band) != gain)
                        eq.SetBandLevel(band, gain);
                }
                _appliedFilterHz = _filterHz;
            }
            catch (Java.Lang.RuntimeException)
            {
                ReleaseFilter();
            }
        }

        private void EnableFilter()
        {
            try
            {
                _equalizer = new global::Android.Media.Audiofx.Equalizer(0, player.AudioSessionId);
                _equalizer.SetEnabled(true);
            }
            catch (Java.Lang.RuntimeException)
            {
                ReleaseFilter();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            player.Completion -= OnCompletion;
            player.SeekComplete -= OnSeekComplete;
            ReleaseFilter();
            player.Release();
            player.Dispose();
        }

        private void ReleaseFilter()
        {
            _equalizer?.Release();
            _equalizer?.Dispose();
            _equalizer = null;
        }

        private void OnSeekComplete(object? sender, EventArgs args)
        {
            player.SeekComplete -= OnSeekComplete;
            if (!_disposed)
                player.Start();
            _seeking = false;
        }

        private void OnCompletion(object? sender, EventArgs args) => _finished = true;
    }

    private readonly Dictionary<(string Path, bool Loop), global::Android.Media.MediaPlayer> _androidPlayers = [];
    private readonly Dictionary<(string Path, bool Loop), SpatialSound> _androidSources = [];
    private readonly List<AndroidPlayback> _androidPlaybacks = [];
    private Vector3 _listenerPosition;
    private Vector3 _listenerRight = Vector3.UnitX;
#else
    private const FMOD.MODE SpatialMode = FMOD.MODE._3D | FMOD.MODE._3D_WORLDRELATIVE;

    private sealed record Playback(string Path, bool Loop, FMOD.Channel Channel, FMOD.Sound? Stream = null,
        FMOD.DSP? LowPass = null, AudioRange? Range = null)
        : IAudioPlayback
    {
        private bool _stopped;

        public bool IsPlaying => !_stopped && Channel.isPlaying(out var playing) == FMOD.RESULT.OK && playing &&
            (Range is not { } range || Channel.getPosition(out var position, FMOD.TIMEUNIT.MS) != FMOD.RESULT.OK ||
             position < range.EndMilliseconds);

        public void SetMix(float volume, float lowPassHz)
        {
            if (_stopped)
                return;
            Channel.setVolume(Math.Clamp(volume, 0f, 1f));
            LowPass?.setParameterFloat((int)FMOD.DSP_LOWPASS_SIMPLE.CUTOFF, lowPassHz);
        }

        public void Dispose()
        {
            if (_stopped)
                return;
            _stopped = true;
            Channel.stop();
            LowPass?.release();
            Stream?.release();
        }
    }
    private FMOD.ChannelGroup _sceneBus, _secondaryBus;
    private FMOD.System? _system;
    private nint _capturePathMemory;
    private bool _offlineCapture;
    private readonly List<Playback> _playbacks = [];
    private readonly Dictionary<(string Path, bool Loop, bool Spatial), FMOD.Sound> _sounds = [];
#endif
    private bool _initialized;
    private bool _disposed;
    private readonly Dictionary<AssetId, string> _extractedAssets = [];

    public void OnInitialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized)
            return;

#if !ANDROID
        try
        {
            Check(FMOD.Factory.System_Create(out var system));
            Check(system.setSoftwareChannels(64));
            var flags = FMOD.INITFLAGS._3D_RIGHTHANDED | FMOD.INITFLAGS.CHANNEL_LOWPASS;
            if (Environment.GetEnvironmentVariable("VECXY_AUDIO_CAPTURE_FILE") is { Length: > 0 } capturePath)
            {
                var fps = int.Parse(Environment.GetEnvironmentVariable("VECXY_AUDIO_CAPTURE_FPS") ?? "30", System.Globalization.CultureInfo.InvariantCulture);
                if (fps < 1 || 48000 % fps != 0) throw new ArgumentOutOfRangeException(nameof(fps), "Capture fps must divide 48000.");
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(capturePath))!);
                Check(system.setOutput(FMOD.OUTPUTTYPE.WAVWRITER_NRT));
                Check(system.setSoftwareFormat(48000, FMOD.SPEAKERMODE.STEREO, 0));
                Check(system.setDSPBufferSize((uint)(48000 / fps), 2));
                _capturePathMemory = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8(Path.GetFullPath(capturePath));
                _offlineCapture = true;
                flags |= FMOD.INITFLAGS.MIX_FROM_UPDATE | FMOD.INITFLAGS.STREAM_FROM_UPDATE;
            }
            Check(system.init(128, flags, _capturePathMemory));
            try
            {
                Check(system.getMasterChannelGroup(out var master));
                Check(system.createChannelGroup("Scene", out _sceneBus));
                Check(master.addGroup(_sceneBus));
                Check(system.createChannelGroup("Secondary", out _secondaryBus));
                Check(master.addGroup(_secondaryBus));
                _system = system;
            }
            catch { system.release(); throw; }
        }
        catch (Exception exception)
        {
            if (Environment.GetEnvironmentVariable("VECXY_AUDIO_CAPTURE_FILE") is { Length: > 0 }) throw;
            // Audio is optional: an unsupported native ABI must not prevent the game from starting.
            Console.Error.WriteLine($"Vecxy.Audio disabled: {exception.Message}");
            _system = null;
        }
#endif
        _initialized = true;
    }

    public void SetSceneMix(AudioBus bus, float volume, float lowPassGain = 1, float pitch = 1)
    {
#if !ANDROID
        if (_system is null) return;
        var group = bus switch
        {
            AudioBus.Scene => _sceneBus,
            AudioBus.Secondary => _secondaryBus,
            _ => throw new ArgumentOutOfRangeException(nameof(bus))
        };
        Check(group.setVolume(Math.Clamp(volume, 0, 1)));
        Check(group.setLowPassGain(Math.Clamp(lowPassGain, 0, 1)));
        Check(group.setPitch(Math.Clamp(pitch, .5f, 2)));
#endif
    }

    public void OnUpdate(float deltaTime)
    {
#if ANDROID
        for (var index = _androidPlaybacks.Count - 1; index >= 0; index--)
        {
            var playback = _androidPlaybacks[index];
            if (playback.IsPlaying)
                continue;
            playback.Dispose();
            _androidPlaybacks.RemoveAt(index);
        }
#else
        if (!_initialized || _system is null)
            return;

        if (!_offlineCapture) Check(_system.Value.update());
        for (var index = _playbacks.Count - 1; index >= 0; index--)
        {
            var playback = _playbacks[index];
            if (playback.IsPlaying)
                continue;
            playback.Dispose();
            _playbacks.RemoveAt(index);
        }
#endif
    }

    /// <summary>Mixes one frame with the normal FMOD graph in explicit offline WAV capture mode.</summary>
    public void RenderOfflineCaptureFrame()
    {
#if !ANDROID
        if (!_offlineCapture || _system is null) throw new InvalidOperationException("Set VECXY_AUDIO_CAPTURE_FILE before engine initialization.");
        Check(_system.Value.update());
#endif
    }

    public void Preload(string assetPath, bool loop = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
            throw new InvalidOperationException("AudioModule is not initialized.");
#if ANDROID
        GetOrCreateAndroidPlayer(assetPath, loop);
#else
        if (_system is null)
            return;
        GetOrCreateSound(assetPath, loop);
#endif
    }

    public void Preload(SoundHandle asset, bool loop = false) => Preload(ResolveAssetPath(asset), loop);

    public void Play(string assetPath, bool loop = false, float volume = 1.0f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
            throw new InvalidOperationException("AudioModule is not initialized.");
#if ANDROID
        var player = GetOrCreateAndroidPlayer(assetPath, loop);
        _androidSources.Remove((ResolveAudioPath(assetPath), loop));
        var clampedVolume = Math.Clamp(volume, 0.0f, 1.0f);
        player.SetVolume(clampedVolume, clampedVolume);
        if (player.IsPlaying)
            player.SeekTo(0);
        player.Start();
#else
        if (_system is null)
            return;
        var sound = GetOrCreateSound(assetPath, loop);
        Check(_system.Value.playSound(sound, _sceneBus, false, out var channel));
        Check(channel.setVolume(Math.Clamp(volume, 0.0f, 1.0f)));
        _playbacks.Add(new Playback(ResolveAudioPath(assetPath), loop, channel));
#endif
    }

    public void Play(SoundHandle asset, bool loop = false, float volume = 1.0f) => Play(ResolveAssetPath(asset), loop, volume);

    public void PlayAt(SoundHandle asset, SpatialSound source, bool loop = false)
        => PlaySpatial(asset, source, loop, tracked: false, range: null);

    public void PrepareStream(SoundHandle asset) => ResolveAssetPath(asset);

    public IAudioPlayback? PlayStreamAt(SoundHandle asset, SpatialSound source, bool loop = false, AudioRange? range = null)
        => PlaySpatial(asset, source, loop, tracked: true, range);

    public IAudioPlayback? PlayStream(SoundHandle asset, bool loop = false, float volume = 1f, AudioRange? range = null, AudioBus bus = AudioBus.Scene)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized) throw new InvalidOperationException("AudioModule is not initialized.");
        if (range is { } segment && (loop || segment.StartMilliseconds >= segment.EndMilliseconds))
            throw new ArgumentOutOfRangeException(nameof(range), "Expected a non-empty range for a one-shot stream.");
        var path = ResolveAssetPath(asset);
        volume = Math.Clamp(volume, 0, 1);
#if ANDROID
        // A non-spatial UI stream stays centred as the listener moves.
        var player = new AndroidPlayback(CreateAndroidPlayer(path, loop), new SpatialSound(Vector3.Zero, Volume: volume), range, spatial: false);
        player.Start(Vector3.Zero, Vector3.UnitX);
        _androidPlaybacks.Add(player);
        return player;
#else
        if (_system is null) return null;
        Check(_system.Value.createStream(path, FMOD.MODE._2D | (loop ? FMOD.MODE.LOOP_NORMAL : FMOD.MODE.LOOP_OFF), out var sound));
        var channel = default(FMOD.Channel);
        try
        {
            var group = bus switch
            {
                AudioBus.Secondary => _secondaryBus,
                AudioBus.Unfiltered => default,
                _ => _sceneBus
            };
            Check(_system.Value.playSound(sound, group, true, out channel));
            Check(channel.setVolume(volume));
            if (range is { StartMilliseconds: > 0 } clip) Check(channel.setPosition(clip.StartMilliseconds, FMOD.TIMEUNIT.MS));
            Check(channel.setPaused(false));
        }
        catch { if (channel.hasHandle()) channel.stop(); sound.release(); throw; }
        var playback = new Playback(path, loop, channel, sound, Range: range);
        _playbacks.Add(playback);
        return playback;
#endif
    }

    private IAudioPlayback? PlaySpatial(SoundHandle asset, SpatialSound source, bool loop, bool tracked, AudioRange? range)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
            throw new InvalidOperationException("AudioModule is not initialized.");
        if (!(source.MinDistance > 0 && source.MaxDistance >= source.MinDistance))
            throw new ArgumentOutOfRangeException(nameof(source), "Expected positive, ordered distance limits.");
        if (range is { } segment && (loop || segment.StartMilliseconds >= segment.EndMilliseconds))
            throw new ArgumentOutOfRangeException(nameof(range), "Expected a non-empty range for a one-shot stream.");

        var path = ResolveAssetPath(asset);
        source = source with { Volume = Math.Clamp(source.Volume, 0f, 1f), Occlusion = Math.Clamp(source.Occlusion, 0f, 1f) };
#if ANDROID
        if (tracked)
        {
            var playback = new AndroidPlayback(CreateAndroidPlayer(path, loop), source, range);
            try
            {
                playback.Start(_listenerPosition, _listenerRight);
                _androidPlaybacks.Add(playback);
                return playback;
            }
            catch
            {
                playback.Dispose();
                throw;
            }
        }

        var player = GetOrCreateAndroidPlayer(path, loop);
        _androidSources[(path, loop)] = source;
        ApplyAndroidSpatialMix(player, source, _listenerPosition, _listenerRight);
        if (player.IsPlaying)
            player.SeekTo(0);
        player.Start();
        return null;
#else
        if (_system is null)
            return null;
        FMOD.Sound sound;
        if (tracked)
            Check(_system.Value.createStream(path,
                SpatialMode | (loop ? FMOD.MODE.LOOP_NORMAL : FMOD.MODE.LOOP_OFF), out sound));
        else
            sound = GetOrCreateSound(path, loop, spatial: true);

        var channel = default(FMOD.Channel);
        var lowPass = default(FMOD.DSP);
        try
        {
            Check(_system.Value.playSound(sound, _sceneBus, true, out channel));
            var position = ToFmodVector(source.Position);
            var velocity = default(FMOD.VECTOR);
            Check(channel.set3DAttributes(ref position, ref velocity));
            Check(channel.set3DMinMaxDistance(source.MinDistance, source.MaxDistance));
            Check(channel.set3DSpread(0));
            Check(channel.set3DOcclusion(source.Occlusion, 0f));
            Check(channel.setVolume(source.Volume));
            if (tracked && source.LowPassHz > 0)
            {
                Check(_system.Value.createDSPByType(FMOD.DSP_TYPE.LOWPASS_SIMPLE, out lowPass));
                Check(lowPass.setParameterFloat((int)FMOD.DSP_LOWPASS_SIMPLE.CUTOFF, source.LowPassHz));
                Check(channel.addDSP(FMOD.CHANNELCONTROL_DSP_INDEX.HEAD, lowPass));
            }
            if (range is { StartMilliseconds: > 0 } clip)
                Check(channel.setPosition(clip.StartMilliseconds, FMOD.TIMEUNIT.MS));
            Check(channel.setPaused(false));
        }
        catch
        {
            if (channel.hasHandle())
                channel.stop();
            if (lowPass.hasHandle())
                lowPass.release();
            if (tracked)
                sound.release();
            throw;
        }
        var playback = new Playback(path, loop, channel, tracked ? sound : null,
            lowPass.hasHandle() ? lowPass : null, range);
        _playbacks.Add(playback);
        return playback;
#endif
    }

    public void SetListener(Vector3 position, Vector3 forward, Vector3 up)
    {
#if ANDROID
        _listenerPosition = position;
        _listenerRight = Vector3.Normalize(Vector3.Cross(forward, up));
        foreach (var (key, source) in _androidSources)
            ApplyAndroidSpatialMix(_androidPlayers[key], source, _listenerPosition, _listenerRight);
        foreach (var playback in _androidPlaybacks)
            if (playback.IsPlaying)
                playback.ApplyMix(_listenerPosition, _listenerRight);
#else
        if (_system is not { } system)
            return;
        var location = ToFmodVector(position);
        var velocity = default(FMOD.VECTOR);
        var facing = ToFmodVector(forward);
        var vertical = ToFmodVector(up);
        Check(system.set3DListenerAttributes(0, ref location, ref velocity, ref facing, ref vertical));
#endif
    }

    public void Stop(string assetPath, bool loop = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
            throw new InvalidOperationException("AudioModule is not initialized.");
        var fullPath = ResolveAudioPath(assetPath);
#if ANDROID
        _androidSources.Remove((fullPath, loop));
        if (_androidPlayers.TryGetValue((fullPath, loop), out var player))
        {
            if (player.IsPlaying)
                player.Pause();
            player.SeekTo(0);
        }
#else
        for (var index = _playbacks.Count - 1; index >= 0; index--)
        {
            var playback = _playbacks[index];
            if (!playback.Path.Equals(fullPath, StringComparison.Ordinal) || playback.Loop != loop)
                continue;
            playback.Dispose();
            _playbacks.RemoveAt(index);
        }
#endif
    }

    public void Stop(SoundHandle asset, bool loop = false) => Stop(ResolveAssetPath(asset), loop);

    public void Pause(string assetPath, bool loop = false)
    {
        var fullPath = ResolveAudioPath(assetPath);
#if ANDROID
        if (_androidPlayers.TryGetValue((fullPath, loop), out var player) && player.IsPlaying)
            player.Pause();
#else
        foreach (var playback in _playbacks.Where(value => value.Path.Equals(fullPath, StringComparison.Ordinal) && value.Loop == loop))
            playback.Channel.setPaused(true);
#endif
    }

    public void Pause(SoundHandle asset, bool loop = false) => Pause(ResolveAssetPath(asset), loop);

    public void Resume(string assetPath, bool loop = false)
    {
        var fullPath = ResolveAudioPath(assetPath);
#if ANDROID
        if (_androidPlayers.TryGetValue((fullPath, loop), out var player) && !player.IsPlaying)
            player.Start();
#else
        foreach (var playback in _playbacks.Where(value => value.Path.Equals(fullPath, StringComparison.Ordinal) && value.Loop == loop))
            playback.Channel.setPaused(false);
#endif
    }

    public void Resume(SoundHandle asset, bool loop = false) => Resume(ResolveAssetPath(asset), loop);

    public void OnShutdown()
    {
        if (!_initialized)
            return;

#if ANDROID
        foreach (var playback in _androidPlaybacks)
            playback.Dispose();
        _androidPlaybacks.Clear();
        foreach (var player in _androidPlayers.Values)
        {
            try
            {
                if (player.IsPlaying)
                    player.Stop();
            }
            finally
            {
                player.Release();
                player.Dispose();
            }
        }
        _androidPlayers.Clear();
        _androidSources.Clear();
#else
        for (var index = _playbacks.Count - 1; index >= 0; index--)
            _playbacks[index].Dispose();
        _playbacks.Clear();
        foreach (var sound in _sounds.Values)
            sound.release();
        _sounds.Clear();

        if (_system is not null)
        {
            _secondaryBus.release();
            _sceneBus.release();
            _system.Value.close();
            _system.Value.release();
            _system = null;
        }
        if (_capturePathMemory != nint.Zero)
        {
            System.Runtime.InteropServices.Marshal.FreeCoTaskMem(_capturePathMemory);
            _capturePathMemory = nint.Zero;
        }
        _offlineCapture = false;
#endif
        _initialized = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        OnShutdown();
        _disposed = true;
    }

    private string ResolveAudioPath(string assetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetPath);
        if (!Path.IsPathRooted(assetPath) && assets.Exists(assetPath))
            return ResolveAssetPath(new SoundHandle(assets.Find(assetPath)));
        var fullPath = Path.IsPathRooted(assetPath)
            ? Path.GetFullPath(assetPath)
            : Path.GetFullPath(assetPath, assets.AssetsDirectory);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Audio file was not found: {fullPath}", fullPath);
        return fullPath;
    }

    private string ResolveAssetPath(IAssetHandle handle)
    {
        if (!assets.Registry.TryGet(handle.Id, out var metadata) || metadata is null)
            throw new KeyNotFoundException($"Unknown audio asset ID: {handle.Id}");

        var loosePath = Path.GetFullPath(metadata.Path, assets.AssetsDirectory);
        if (File.Exists(loosePath))
            return loosePath;
        if (_extractedAssets.TryGetValue(handle.Id, out var cached) && File.Exists(cached))
            return cached;

        // Native audio backends consume seekable files. Materialize only requested
        // packaged sounds into the process temp directory instead of shipping a
        // second loose copy of the complete Sounds tree.
        var directory = Path.Combine(Path.GetTempPath(), "vecxy-audio");
        Directory.CreateDirectory(directory);
        var extension = Path.GetExtension(metadata.Path);
        var path = Path.Combine(directory, handle.Id + extension);
        File.WriteAllBytes(path, assets.ReadAllBytes(handle));
        _extractedAssets[handle.Id] = path;
        return path;
    }

#if ANDROID
    private static void ApplyAndroidSpatialMix(global::Android.Media.MediaPlayer player, SpatialSound source,
        Vector3 listenerPosition, Vector3 listenerRight)
    {
        var offset = source.Position - listenerPosition;
        var distance = offset.Length();
        var pan = distance > .001f ? Vector3.Dot(offset / distance, listenerRight) : 0f;
        var gain = source.Volume * (1f - source.Occlusion) *
                   (source.MinDistance / Math.Clamp(distance, source.MinDistance, source.MaxDistance));
        player.SetVolume(gain * MathF.Sqrt(Math.Clamp(1f - pan, 0f, 1f)),
            gain * MathF.Sqrt(Math.Clamp(1f + pan, 0f, 1f)));
    }

    private global::Android.Media.MediaPlayer GetOrCreateAndroidPlayer(string assetPath, bool loop)
    {
        var fullPath = ResolveAudioPath(assetPath);
        var key = (fullPath, loop);
        if (_androidPlayers.TryGetValue(key, out var cached))
            return cached;

        var player = CreateAndroidPlayer(fullPath, loop);
        _androidPlayers.Add(key, player);
        return player;
    }

    private static global::Android.Media.MediaPlayer CreateAndroidPlayer(string fullPath, bool loop)
    {
        var player = new global::Android.Media.MediaPlayer();
        try
        {
            player.SetDataSource(fullPath);
            player.Looping = loop;
            player.Prepare();
            return player;
        }
        catch
        {
            player.Release();
            player.Dispose();
            throw;
        }
    }
#else
    private static FMOD.VECTOR ToFmodVector(Vector3 value) => new() { x = value.X, y = value.Y, z = value.Z };

    private FMOD.Sound GetOrCreateSound(string assetPath, bool loop, bool spatial = false)
    {
        var fullPath = ResolveAudioPath(assetPath);
        var key = (fullPath, loop, spatial);
        if (_sounds.TryGetValue(key, out var cached))
            return cached;

        var mode = (spatial ? SpatialMode : FMOD.MODE._2D) |
                   (loop ? FMOD.MODE.LOOP_NORMAL | FMOD.MODE.CREATESTREAM : FMOD.MODE.LOOP_OFF);
        Check(_system!.Value.createSound(fullPath, mode, out var sound));
        _sounds.Add(key, sound);
        return sound;
    }

    private static void Check(FMOD.RESULT result)
    {
        if (result != FMOD.RESULT.OK)
            throw new InvalidOperationException($"FMOD error: {result} - {FMOD.Error.String(result)}");
    }
#endif
}
