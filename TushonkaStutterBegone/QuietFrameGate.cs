using System;

namespace TushonkaStutterBegone;

/// <summary>
/// Framerate-agnostic quiet-frame check shared by TSB background work. It samples observed unscaled
/// frame times and compares the current frame against a rolling fast baseline (20th percentile over
/// the last ~2 seconds): quiet when the frame is at or below max(12 ms, baseline * 1.2), with a short
/// cooldown after a frame above the threshold. No target-FPS or refresh-rate assumptions.
/// </summary>
internal sealed class QuietFrameGate
{
    private const double FloorMs = 12.0;
    private const double BaselineFactor = 1.2;
    private const double WindowSeconds = 2.0;
    private const double Percentile = 0.20;
    private const int MaxSamples = 512;
    private const int CooldownFrames = 2;

    private readonly double[] _times = new double[MaxSamples];
    private readonly double[] _durations = new double[MaxSamples];
    private readonly double[] _scratch = new double[MaxSamples];
    private int _next;
    private int _count;
    private double _cumulativeSeconds;
    private long _lastFrame = -1;
    private bool _quiet;
    private double _baselineMs;
    private double _thresholdMs;
    private double _frameMs;
    private int _cooldownLeft;
    private long _samples;
    private long _passes;
    private long _skips;
    private long _spikeSkips;
    private long _cooldownSkips;

    internal double BaselineMs => _baselineMs;
    internal double ThresholdMs => _thresholdMs;
    internal double FrameMs => _frameMs;
    internal bool IsQuiet => _quiet;
    internal long Samples => _samples;
    internal long Passes => _passes;
    internal long Skips => _skips;
    internal long SpikeSkips => _spikeSkips;
    internal long CooldownSkips => _cooldownSkips;

    internal void Reset()
    {
        _next = 0;
        _count = 0;
        _cumulativeSeconds = 0.0;
        _lastFrame = -1;
        _quiet = false;
        _baselineMs = 0.0;
        _thresholdMs = FloorMs;
        _frameMs = 0.0;
        _cooldownLeft = 0;
        _samples = 0;
        _passes = 0;
        _skips = 0;
        _spikeSkips = 0;
        _cooldownSkips = 0;
    }

    /// <summary>Samples one frame; repeated calls with the same frame number return the cached result.</summary>
    internal bool Sample(long frame, double frameMs)
    {
        if (frame == _lastFrame) return _quiet;
        _lastFrame = frame;
        if (!double.IsFinite(frameMs) || frameMs < 0.0) frameMs = 0.0;
        _frameMs = frameMs;
        _samples++;
        _cumulativeSeconds += frameMs / 1000.0;
        _times[_next] = _cumulativeSeconds;
        _durations[_next] = frameMs;
        _next = (_next + 1) % MaxSamples;
        if (_count < MaxSamples) _count++;

        int n = 0;
        for (int i = 0; i < _count; i++)
        {
            int idx = _next - 1 - i;
            if (idx < 0) idx += MaxSamples;
            if (_cumulativeSeconds - _times[idx] > WindowSeconds) break;
            _scratch[n++] = _durations[idx];
        }
        Array.Sort(_scratch, 0, n);
        int pctIndex = (int)((n - 1) * Percentile);
        _baselineMs = _scratch[pctIndex];
        _thresholdMs = Math.Max(FloorMs, _baselineMs * BaselineFactor);

        if (frameMs > _thresholdMs)
        {
            _quiet = false;
            _cooldownLeft = CooldownFrames;
            _skips++;
            _spikeSkips++;
        }
        else if (_cooldownLeft > 0)
        {
            _cooldownLeft--;
            _quiet = false;
            _skips++;
            _cooldownSkips++;
        }
        else
        {
            _quiet = true;
            _passes++;
        }
        return _quiet;
    }
}
