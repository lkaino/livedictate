using System.IO;
using Concentus;
using Concentus.Oggfile;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace TeamsCaptionsSaver.Desktop.Audio;

/// <summary>
/// Plays a stretch of a recorded Ogg Opus part on the default speakers, with pause and seeking. The two
/// recorded channels (me and the others) are played together, evened out in loudness.
/// </summary>
public sealed class ClipPlayer : IDisposable
{
    private const int Rate = 48000;

    private WasapiOut? _output;
    private RawSourceWaveStream? _stream;
    private int _loads;

    /// <summary>Playing started, paused or ended.</summary>
    public event Action? StateChanged;

    public bool IsLoaded => _stream != null;
    public bool IsPlaying => _output?.PlaybackState == PlaybackState.Playing;
    public TimeSpan Length => _stream?.TotalTime ?? TimeSpan.Zero;

    public TimeSpan Position
    {
        get => _stream?.CurrentTime ?? TimeSpan.Zero;
        set
        {
            if (_stream == null) return;
            var t = value < TimeSpan.Zero ? TimeSpan.Zero : value > _stream.TotalTime ? _stream.TotalTime : value;
            long bytes = (long)(t.TotalSeconds * Rate) * _stream.WaveFormat.BlockAlign;
            _stream.Position = Math.Min(bytes, _stream.Length);
        }
    }

    /// <summary>Decodes the clip (in the background) and plays it from the start.</summary>
    /// <returns>False if a newer clip was asked for meanwhile, or nothing could be decoded.</returns>
    public async Task<bool> LoadAsync(string path, TimeSpan from, TimeSpan length)
    {
        int load = ++_loads;
        Unload();
        var samples = await Task.Run(() => Decode(path, from, length));
        if (load != _loads || samples.Length == 0) return false;
        var bytes = new byte[samples.Length * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        _stream = new RawSourceWaveStream(new MemoryStream(bytes), WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2));
        _output = new WasapiOut(AudioClientShareMode.Shared, 100); // events come back on this (UI) thread
        _output.PlaybackStopped += (_, _) => StateChanged?.Invoke();
        _output.Init(_stream);
        Play();
        return true;
    }

    public void Play()
    {
        if (_output == null || _stream == null) return;
        if (_stream.Position >= _stream.Length) _stream.Position = 0;
        _output.Play();
        StateChanged?.Invoke();
    }

    public void Pause()
    {
        if (_output?.PlaybackState != PlaybackState.Playing) return;
        _output.Pause();
        StateChanged?.Invoke();
    }

    private void Unload()
    {
        var output = _output;
        _output = null;
        if (output != null)
        {
            output.Stop();
            output.Dispose();
        }
        _stream?.Dispose();
        _stream = null;
    }

    public void Dispose()
    {
        _loads++;
        Unload();
    }

    /// <summary>Interleaved stereo samples of the stretch, both channels mixed into each ear.</summary>
    internal static float[] Decode(string path, TimeSpan from, TimeSpan length)
    {
        // The part being recorded is still open for writing: share it.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var decoder = OpusCodecFactory.CreateDecoder(Rate, 2); // a mono part decodes as two equal channels
        var ogg = new OpusOggReadStream(decoder, file);
        long skip = (long)(from.TotalSeconds * Rate); // frames to drop before the clip starts
        if (from > TimeSpan.Zero && ogg.CanSeek)
        {
            try
            {
                ogg.SeekTo(from);
                skip = Math.Max(0, (long)((from - ogg.CurrentTime).TotalSeconds * Rate));
            }
            catch (Exception)
            {
                file.Position = 0;
                ogg = new OpusOggReadStream(OpusCodecFactory.CreateDecoder(Rate, 2), file);
            }
        }

        long wanted = (long)(length.TotalSeconds * Rate);
        var mono = new List<float>((int)Math.Min(wanted, 60L * Rate));
        while (mono.Count < wanted && ogg.HasNextPacket)
        {
            var packet = ogg.DecodeNextPacket();
            if (packet == null) continue;
            for (int i = 0; i + 1 < packet.Length && mono.Count < wanted; i += 2)
            {
                if (skip > 0)
                {
                    skip--;
                    continue;
                }
                mono.Add((packet[i] + packet[i + 1]) / 65536f);
            }
        }

        float peak = 0;
        foreach (var s in mono) peak = Math.Max(peak, Math.Abs(s));
        float gain = peak > 0.001f ? Math.Min(6f, 0.9f / peak) : 1f; // quiet recordings louder, up to 6x
        var stereo = new float[mono.Count * 2];
        for (int i = 0; i < mono.Count; i++) stereo[2 * i] = stereo[2 * i + 1] = mono[i] * gain;
        return stereo;
    }
}
