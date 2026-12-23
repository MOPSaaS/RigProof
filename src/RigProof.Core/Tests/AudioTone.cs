// NAudio 3 marks WasapiOut/WasapiCapture obsolete in favour of the Builder APIs. They still work; migration is tracked in BACKLOG.md.
#pragma warning disable CS0618
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace RigProof.Core.Tests;

/// <summary>Which speaker channel a test tone should come out of.</summary>
public enum ToneChannel
{
    Both,
    Left,
    Right,
}

/// <summary>Plays a short sine tone on the default speakers, used by the audio test and the manual speaker check.</summary>
public static class AudioTonePlayer
{
    /// <summary>Plays the tone and returns when it has finished. Gain is a linear 0..1 amplitude.</summary>
    public static async Task PlayAsync(ToneChannel channel, double frequency, TimeSpan duration, double gain, CancellationToken ct)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var mix = device.AudioClient.MixFormat;
        var provider = new ToneProvider(mix.SampleRate, mix.Channels, frequency, duration, gain, channel);

        using var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
        output.Init(provider);
        output.Play();
        var deadline = DateTime.UtcNow + duration + TimeSpan.FromMilliseconds(400);
        while (output.PlaybackState == PlaybackState.Playing && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, ct).ConfigureAwait(false);
        }

        output.Stop();
    }

    private sealed class ToneProvider : IWaveProvider
    {
        private readonly int _channels;
        private readonly double _step;
        private readonly long _totalFrames;
        private readonly double _gain;
        private readonly ToneChannel _target;
        private readonly int _fadeFrames;
        private double _phase;
        private long _frame;

        public ToneProvider(int sampleRate, int channels, double frequency, TimeSpan duration, double gain, ToneChannel target)
        {
            _channels = Math.Max(1, channels);
            _step = 2 * Math.PI * frequency / sampleRate;
            _totalFrames = (long)(duration.TotalSeconds * sampleRate);
            _gain = gain;
            _target = target;
            _fadeFrames = Math.Max(1, sampleRate / 50);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, _channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<byte> buffer)
        {
            var frameBytes = _channels * 4;
            var frames = Math.Min(buffer.Length / frameBytes, (int)Math.Min(int.MaxValue, _totalFrames - _frame));
            for (var i = 0; i < frames; i++)
            {
                var fade = Math.Min(1.0, Math.Min(_frame + 1, _totalFrames - _frame) / (double)_fadeFrames);
                var sample = (float)(Math.Sin(_phase) * _gain * fade);
                _phase += _step;
                _frame++;
                for (var c = 0; c < _channels; c++)
                {
                    var audible = _target switch
                    {
                        ToneChannel.Left => c == 0,
                        ToneChannel.Right => c == 1 || (_channels == 1),
                        _ => true,
                    };
                    BitConverter.TryWriteBytes(buffer.Slice(i * frameBytes + c * 4, 4), audible ? sample : 0f);
                }
            }

            return frames * frameBytes;
        }
    }
}
