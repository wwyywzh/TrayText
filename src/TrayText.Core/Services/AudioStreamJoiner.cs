namespace TrayText.Core.Services;

/// <summary>
/// 借鉴 fastrepl/anarlog 的双路音频对齐器：
/// 将麦克风（左声道）与系统回环（右声道）的定长音频块对齐；
/// 当某一路因静音（例如 WASAPI Loopback 无声音输出时停止回调）或设备短时重连而落后超过 MaxLag 块时，
/// 自动为该路补等长零静音帧，避免双轨时间轴漂移或内存积压。
/// </summary>
public sealed class AudioStreamJoiner
{
    public const int DefaultMaxLag = 4;
    public const int DefaultMaxQueueSize = 30;

    private readonly Queue<float[]> _mic = new();
    private readonly Queue<float[]> _speaker = new();
    private readonly int _maxLag;
    private readonly int _maxQueueSize;

    public AudioStreamJoiner(int maxLag = DefaultMaxLag, int maxQueueSize = DefaultMaxQueueSize)
    {
        _maxLag = Math.Max(1, maxLag);
        _maxQueueSize = Math.Max(_maxLag + 2, maxQueueSize);
    }

    public int MicBufferedCount => _mic.Count;
    public int SpeakerBufferedCount => _speaker.Count;

    public void PushMic(float[] chunk)
    {
        if (chunk.Length == 0) return;
        _mic.Enqueue(chunk);
        while (_mic.Count > _maxQueueSize)
        {
            _mic.Dequeue();
        }
    }

    public void PushSpeaker(float[] chunk)
    {
        if (chunk.Length == 0) return;
        _speaker.Enqueue(chunk);
        while (_speaker.Count > _maxQueueSize)
        {
            _speaker.Dequeue();
        }
    }

    public void Clear()
    {
        _mic.Clear();
        _speaker.Clear();
    }

    public bool TryPopPair(bool micReady, bool speakerReady, out float[] mic, out float[] speaker)
    {
        if (!micReady)
        {
            _mic.Clear();
        }

        if (!speakerReady)
        {
            _speaker.Clear();
        }

        if (!micReady && _speaker.Count > 0)
        {
            speaker = _speaker.Dequeue();
            mic = new float[speaker.Length];
            return true;
        }

        if (!speakerReady && _mic.Count > 0)
        {
            mic = _mic.Dequeue();
            speaker = new float[mic.Length];
            return true;
        }

        if (_mic.Count > 0 && _speaker.Count > 0)
        {
            mic = _mic.Dequeue();
            speaker = _speaker.Dequeue();
            return true;
        }

        if (_mic.Count > _maxLag && _speaker.Count == 0)
        {
            mic = _mic.Dequeue();
            speaker = new float[mic.Length];
            return true;
        }

        if (_speaker.Count > _maxLag && _mic.Count == 0)
        {
            speaker = _speaker.Dequeue();
            mic = new float[speaker.Length];
            return true;
        }

        mic = [];
        speaker = [];
        return false;
    }

    /// <summary>
    /// 停止录制时刷出队列中剩余未配对的尾块。
    /// </summary>
    public List<(float[] Mic, float[] Speaker)> DrainRemaining()
    {
        var list = new List<(float[], float[])>();
        while (_mic.Count > 0 || _speaker.Count > 0)
        {
            if (_mic.Count > 0 && _speaker.Count > 0)
            {
                list.Add((_mic.Dequeue(), _speaker.Dequeue()));
            }
            else if (_mic.Count > 0)
            {
                var m = _mic.Dequeue();
                list.Add((m, new float[m.Length]));
            }
            else
            {
                var s = _speaker.Dequeue();
                list.Add((new float[s.Length], s));
            }
        }

        return list;
    }

    /// <summary>
    /// 将左声道（麦克风）与右声道（系统输出）打包为 16-bit PCM 立体声交错字节流。
    /// </summary>
    public static byte[] InterleaveStereo16(ReadOnlySpan<float> mic, ReadOnlySpan<float> speaker)
    {
        var frames = Math.Max(mic.Length, speaker.Length);
        var bytes = new byte[frames * 4];
        for (var i = 0; i < frames; i++)
        {
            var left = i < mic.Length ? FloatToInt16(mic[i]) : (short)0;
            var right = i < speaker.Length ? FloatToInt16(speaker[i]) : (short)0;
            var offset = i * 4;
            bytes[offset] = (byte)(left & 0xFF);
            bytes[offset + 1] = (byte)((left >> 8) & 0xFF);
            bytes[offset + 2] = (byte)(right & 0xFF);
            bytes[offset + 3] = (byte)((right >> 8) & 0xFF);
        }

        return bytes;
    }

    public static float ComputePeakLevel(ReadOnlySpan<float> samples)
    {
        var peak = 0f;
        for (var i = 0; i < samples.Length; i++)
        {
            var abs = MathF.Abs(samples[i]);
            if (abs > peak) peak = abs;
        }

        return Math.Clamp(peak, 0f, 1f);
    }

    private static short FloatToInt16(float sample)
    {
        var clamped = Math.Clamp(sample, -1f, 1f);
        return (short)MathF.Round(clamped * short.MaxValue);
    }
}
