using System.Diagnostics;
using Silk.NET.OpenGL;

namespace Vecxy.Rendering;

// Opt-in async GPU timing. No glFinish or query-result waits on the render thread.
internal sealed class RenderProfiler(GraphicsDevice device) : IDisposable
{
    private readonly Queue<(uint Query, string Name, double Cpu, int Draws)> _pending = [];
    private readonly Stack<uint> _free = [];
    private readonly Dictionary<string, (double Cpu, double Gpu, long Draws, int Count)> _totals = [];
    private uint _current;
    private string _name = "";
    private long _start;
    private int _draws;
    private int _frames;
    private long _previousFrame;
    private readonly List<double> _frameTimes = [];

    public void Begin(string name, int draws)
    {
        _name = name; _draws = draws;
        _current = _free.TryPop(out var query) ? query : device.GL.GenQuery();
        device.GL.BeginQuery(QueryTarget.TimeElapsed, _current);
        _start = Stopwatch.GetTimestamp();
    }

    public void End(int draws)
    {
        var cpu = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        device.GL.EndQuery(QueryTarget.TimeElapsed);
        _pending.Enqueue((_current, _name, cpu, draws - _draws));
    }

    public void Frame()
    {
        var now = Stopwatch.GetTimestamp();
        if (_previousFrame != 0) _frameTimes.Add(Stopwatch.GetElapsedTime(_previousFrame, now).TotalMilliseconds);
        _previousFrame = now;
        while (_pending.TryPeek(out var item))
        {
            device.GL.GetQueryObject(item.Query, QueryObjectParameterName.ResultAvailable, out uint ready);
            if (ready == 0) break;
            device.GL.GetQueryObject(item.Query, QueryObjectParameterName.Result, out ulong nanoseconds);
            _pending.Dequeue(); _free.Push(item.Query);
            var t = _totals.GetValueOrDefault(item.Name);
            _totals[item.Name] = (t.Cpu + item.Cpu, t.Gpu + nanoseconds / 1e6, t.Draws + item.Draws, t.Count + 1);
        }
        if (++_frames % 120 != 0) return;
        if (_frameTimes.Count > 0)
        {
            _frameTimes.Sort();
            Console.WriteLine($"Render profile Frame: median {_frameTimes[_frameTimes.Count/2]:F3} ms, p95 {_frameTimes[(int)(_frameTimes.Count*.95)]:F3} ms, FPS {1000/_frameTimes.Average():F1}");
            _frameTimes.Clear();
        }
        foreach (var (name, t) in _totals)
            Console.WriteLine($"Render profile {name}: CPU {t.Cpu/t.Count:F3} ms, GPU {t.Gpu/t.Count:F3} ms, draws {t.Draws/(double)t.Count:F1}, n={t.Count}");
        _totals.Clear();
    }

    public void Dispose()
    {
        foreach (var item in _pending) device.GL.DeleteQuery(item.Query);
        foreach (var query in _free) device.GL.DeleteQuery(query);
    }
}
