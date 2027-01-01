using NAudio.Wave;

namespace Lumina.LanguageLab;

/// <summary>Short 16 kHz mono microphone capture for shadowing, in the float format tinyasr expects.</summary>
public sealed class MicRecorder : IDisposable
{
    public const int MaxSeconds = 60;
    const int MaxSamples = MaxSeconds * 16000;
    WaveInEvent? _waveIn;
    readonly List<float> _samples = new();
    readonly object _gate = new();

    public bool Recording => _waveIn != null;
    public bool Truncated { get; private set; }
    public double Seconds { get { lock (_gate) return _samples.Count / 16000.0; } }

    public void Start(int device = 0)
    {
        if (_waveIn != null) return;
        if (WaveInEvent.DeviceCount <= 0) throw new InvalidOperationException("No microphone was found.");
        lock (_gate) { _samples.Clear(); Truncated = false; }
        var wi = new WaveInEvent
        {
            DeviceNumber = Math.Clamp(device, 0, WaveInEvent.DeviceCount - 1),
            WaveFormat = new WaveFormat(16000, 16, 1),
            BufferMilliseconds = 80,
            NumberOfBuffers = 3,
        };
        wi.DataAvailable += (_, e) =>
        {
            lock (_gate)
            {
                for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
                {
                    if (_samples.Count >= MaxSamples) { Truncated = true; break; }
                    short sample = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
                    _samples.Add(sample / 32768f);
                }
            }
        };
        wi.StartRecording();
        _waveIn = wi;
    }

    public float[] Stop()
    {
        var wi = _waveIn;
        _waveIn = null;
        if (wi != null)
        {
            try { wi.StopRecording(); } catch { }
            wi.Dispose();
        }
        lock (_gate) return _samples.ToArray();
    }

    public void Dispose() => Stop();
}
