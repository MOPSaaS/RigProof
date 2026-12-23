// NAudio 3 marks WasapiOut/WasapiCapture obsolete in favour of the Builder APIs. They still work; migration is tracked in BACKLOG.md.
#pragma warning disable CS0618
using NAudio.CoreAudioApi;
using NAudio.Wave;
using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>
/// Playback and recording devices, mute state, and an automatic speaker-to-microphone loopback: a short
/// tone is played and the microphone checks that it was heard.
/// </summary>
public sealed class AudioTest : IHealthTest
{
    private const double ToneHz = 1000;

    public string Id => "audio";
    public string Title => "Audio";
    public int Weight => 8;

    public async Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("Audio: listing devices");
        using var enumerator = new MMDeviceEnumerator();

        var playback = List(enumerator, DataFlow.Render, result, "Playback");
        var capture = List(enumerator, DataFlow.Capture, result, "Recording");

        if (playback == 0)
        {
            result.AddFinding(Severity.Critical, "No working audio output", "Windows found no active speakers or headphones.",
                "Install the audio driver. If a driver cannot fix it, the sound hardware may be dead.");
            result.Summary = "No audio output.";
            return;
        }

        if (capture == 0)
        {
            result.AddFinding(ctx.Machine.IsLaptop ? Severity.Warning : Severity.Info, "No microphone found",
                ctx.Machine.IsLaptop ? "Laptops normally have a built-in microphone, but none is active." : "Desktops often have no microphone built in.",
                ctx.Machine.IsLaptop ? "Check privacy switches, BIOS settings and the audio driver." : "Not a fault by itself.");
        }

        ct.ThrowIfCancellationRequested();

        double? volume = null;
        var muted = false;
        try
        {
            using var render = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            volume = render.AudioEndpointVolume.MasterVolumeLevelScalar;
            muted = render.AudioEndpointVolume.Mute;
            result.AddMetric("Default output", render.FriendlyName);
            result.AddMetric("Output volume", muted ? "Muted" : $"{volume * 100:0}%");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            result.AddFinding(Severity.Warning, "No default audio output", "Devices exist but none is set as the default.", "Pick an output in Windows sound settings.");
        }

        if (capture == 0)
        {
            result.Summary = $"{playback} output device(s), no microphone.";
            result.AddMetric("Speaker to microphone test", "Skipped (no microphone)");
            return;
        }

        if (muted || volume is < 0.05)
        {
            result.AddMetric("Speaker to microphone test", "Skipped (volume is muted or near zero)");
            result.AddFinding(Severity.Info, "Speaker test skipped because the volume is off",
                "The automatic test plays a quiet tone and needs the speakers audible.", "Turn the volume up to about 40% and re-run.");
            result.Summary = $"{playback} output, {capture} input device(s).";
            return;
        }

        ctx.Progress.Status("Audio: playing a test tone and listening with the microphone");
        try
        {
            var loop = await Loopback(ct).ConfigureAwait(false);
            result.AddMetric("Microphone background level", $"{loop.NoiseDbfs:0} dBFS");
            result.AddMetric("Speaker to microphone test", loop.ToneDb >= 10 ? $"Tone heard (+{loop.ToneDb:0} dB over background)" : $"Tone not clearly heard ({loop.ToneDb:0} dB)");

            if (loop.NoiseDbfs < -95)
            {
                result.AddFinding(ctx.Machine.IsLaptop ? Severity.Warning : Severity.Info, "Microphone records pure silence",
                    "The default microphone input is completely silent, not even background noise.",
                    ctx.Machine.IsLaptop
                        ? "Check the Windows microphone privacy switch for desktop apps, a hardware mute key, or a broken microphone."
                        : "Often a virtual or unplugged microphone is the default. Check the Windows microphone privacy switch if a real one is plugged in.");
            }
            else if (loop.ToneDb < 10)
            {
                result.AddFinding(Severity.Info, "Speaker tone was not picked up by the microphone",
                    "A tone was played but the microphone did not clearly hear it.",
                    "May be a quiet room setting, headphones plugged in, or faulty speakers. Use the manual Speaker test to listen yourself.");
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            result.AddFinding(Severity.Info, "Could not run the automatic audio test", ex.Message, "Use the manual Speaker test to listen yourself.");
        }

        result.Summary = $"{playback} output, {capture} input device(s).";
    }

    private static int List(MMDeviceEnumerator enumerator, DataFlow flow, ComponentResult result, string label)
    {
        var active = 0;
        var names = new List<string>();
        foreach (var d in enumerator.EnumerateAudioEndPoints(flow, DeviceState.All))
        {
            using (d)
            {
                var state = d.State;
                if (state == DeviceState.Active)
                {
                    active++;
                    names.Add(d.FriendlyName);
                }
                else if (state == DeviceState.Unplugged)
                {
                    names.Add($"{d.FriendlyName} (unplugged)");
                }
            }
        }

        result.AddMetric($"{label} devices", names.Count == 0 ? "None" : string.Join("; ", names));
        return active;
    }

    private readonly record struct LoopbackResult(double NoiseDbfs, double ToneDb);

    private static async Task<LoopbackResult> Loopback(CancellationToken ct)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var mic = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        using var recorder = new WasapiCapture(mic);
        var format = recorder.WaveFormat;
        var samples = new List<float>(format.SampleRate * 3);
        var sync = new object();

        recorder.DataAvailable += (_, e) =>
        {
            var mono = ToMono(e.Buffer, e.BytesRecorded, format);
            lock (sync)
            {
                samples.AddRange(mono);
            }
        };

        recorder.StartRecording();
        try
        {
            await Task.Delay(700, ct).ConfigureAwait(false);
            await AudioTonePlayer.PlayAsync(ToneChannel.Both, ToneHz, TimeSpan.FromMilliseconds(900), 0.2, ct).ConfigureAwait(false);
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        finally
        {
            recorder.StopRecording();
        }

        float[] all;
        lock (sync)
        {
            all = samples.ToArray();
        }

        var rate = format.SampleRate;
        float[] Slice(double fromSec, double toSec)
        {
            var a = Math.Clamp((int)(fromSec * rate), 0, all.Length);
            var b = Math.Clamp((int)(toSec * rate), a, all.Length);
            return all[a..b];
        }

        var background = Slice(0.15, 0.6);
        var tone = Slice(0.95, 1.45);
        if (background.Length < rate / 10 || tone.Length < rate / 10)
        {
            return new LoopbackResult(-120, 0);
        }

        var rms = Math.Sqrt(background.Sum(s => (double)s * s) / background.Length);
        var noiseDb = 20 * Math.Log10(Math.Max(rms, 1e-7));
        var basePower = Goertzel(background, rate, ToneHz);
        var tonePower = Goertzel(tone, rate, ToneHz);
        var ratioDb = 10 * Math.Log10((tonePower + 1e-12) / (basePower + 1e-12));
        return new LoopbackResult(noiseDb, ratioDb);
    }

    private static double Goertzel(float[] samples, int sampleRate, double frequency)
    {
        var w = 2 * Math.PI * frequency / sampleRate;
        var coeff = 2 * Math.Cos(w);
        double s1 = 0, s2 = 0;
        foreach (var x in samples)
        {
            var s0 = x + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }

        var power = s1 * s1 + s2 * s2 - coeff * s1 * s2;
        return power / ((double)samples.Length * samples.Length);
    }

    private static float[] ToMono(byte[] buffer, int count, WaveFormat format)
    {
        var standard = format is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : format;
        var bytesPerSample = standard.BitsPerSample / 8;
        var channels = Math.Max(1, standard.Channels);
        var frames = count / (bytesPerSample * channels);
        var mono = new float[frames];
        var isFloat = standard.Encoding == WaveFormatEncoding.IeeeFloat;

        for (var f = 0; f < frames; f++)
        {
            double sum = 0;
            for (var c = 0; c < channels; c++)
            {
                var o = (f * channels + c) * bytesPerSample;
                sum += isFloat && bytesPerSample == 4
                    ? BitConverter.ToSingle(buffer, o)
                    : bytesPerSample switch
                    {
                        2 => BitConverter.ToInt16(buffer, o) / 32768.0,
                        3 => ((buffer[o] << 8 | buffer[o + 1] << 16 | buffer[o + 2] << 24) >> 8) / 8388608.0,
                        4 => BitConverter.ToInt32(buffer, o) / 2147483648.0,
                        _ => 0,
                    };
            }

            mono[f] = (float)(sum / channels);
        }

        return mono;
    }
}
