namespace TrayText.Core.Services;

public readonly record struct SpeechSegmentRange(int StartFrame, int EndFrame)
{
    public int FrameCount => Math.Max(0, EndFrame - StartFrame);
}

/// <summary>
/// 轻量本地语音端点/静音切分器：
/// 将长音频按自然停顿切分为带精确起止时间偏移的短语音片段，并自动跳过纯静音区间。
/// 主要用于不输出逐句时间戳的本地 STT（如 Hex CLI），以恢复时间线、双声道交替对话与跨声道串音去重。
/// </summary>
public static class SpeechSegmentDetector
{
    public static List<SpeechSegmentRange> DetectSegments(
        ReadOnlySpan<float> monoSamples,
        int sampleRate,
        double maxSegmentSeconds = 25.0,
        double silenceSplitMs = 800.0,
        double minSpeechMs = 280.0,
        double prePadMs = 200.0,
        double postPadMs = 250.0)
    {
        if (monoSamples.IsEmpty || sampleRate <= 0)
        {
            return [];
        }

        const int frameMs = 20;
        var frameSize = Math.Max(1, sampleRate * frameMs / 1000);
        var frameCount = (monoSamples.Length + frameSize - 1) / frameSize;
        if (frameCount == 0)
        {
            return [];
        }

        var rms = new float[frameCount];
        var maxRms = 0f;
        for (var f = 0; f < frameCount; f++)
        {
            var start = f * frameSize;
            var end = Math.Min(monoSamples.Length, start + frameSize);
            double sumSq = 0;
            for (var i = start; i < end; i++)
            {
                var v = monoSamples[i];
                sumSq += v * v;
            }

            var val = MathF.Sqrt((float)(sumSq / Math.Max(1, end - start)));
            rms[f] = val;
            if (val > maxRms)
            {
                maxRms = val;
            }
        }

        // 整段能量过低直接判为静音
        if (maxRms < 0.0025f)
        {
            return [];
        }

        // 以 10% 分位作为底噪估计，同时上限受限于 maxRms，防止无停顿连续讲话被底噪误杀
        var sorted = new float[frameCount];
        Array.Copy(rms, sorted, frameCount);
        Array.Sort(sorted);
        var noiseFloor = sorted[Math.Clamp((int)(frameCount * 0.10), 0, frameCount - 1)];

        var upperCap = Math.Min(0.020f, maxRms * 0.45f);
        var lowerCap = Math.Min(0.003f, upperCap);
        var threshold = Math.Clamp(Math.Max(noiseFloor * 2.2f, maxRms * 0.05f), lowerCap, upperCap);

        var silenceSplitFrames = Math.Max(1, (int)Math.Round(silenceSplitMs / frameMs));
        var softSilenceFrames = Math.Max(1, (int)Math.Round(300.0 / frameMs));
        var minSpeechFrames = Math.Max(1, (int)Math.Round(minSpeechMs / frameMs));
        var prePadFrames = Math.Max(0, (int)Math.Round(prePadMs / frameMs));
        var postPadFrames = Math.Max(0, (int)Math.Round(postPadMs / frameMs));
        var maxSegFrames = Math.Max(minSpeechFrames + 5, (int)Math.Round(maxSegmentSeconds * 1000.0 / frameMs));
        var softSplitStartFrames = Math.Max(minSpeechFrames + 5, (int)Math.Round(maxSegFrames * 0.65));

        var rawSegments = new List<(int StartF, int EndF)>();
        var inSpeech = false;
        var segStartF = 0;
        var lastSpeechF = 0;
        var activeCount = 0;
        var silenceRun = 0;

        for (var f = 0; f < frameCount; f++)
        {
            var isSpeech = rms[f] >= threshold;
            if (!inSpeech)
            {
                if (isSpeech)
                {
                    inSpeech = true;
                    segStartF = f;
                    lastSpeechF = f;
                    activeCount = 1;
                    silenceRun = 0;
                }

                continue;
            }

            if (isSpeech)
            {
                lastSpeechF = f;
                activeCount++;
                silenceRun = 0;
            }
            else
            {
                silenceRun++;
            }

            var currentLen = f - segStartF + 1;
            var hitNormalSilence = silenceRun >= silenceSplitFrames;
            var hitSoftSilence = currentLen >= softSplitStartFrames && silenceRun >= softSilenceFrames;
            var hitHardMax = currentLen >= maxSegFrames;

            if (hitNormalSilence || hitSoftSilence)
            {
                if (activeCount >= minSpeechFrames)
                {
                    rawSegments.Add((segStartF, lastSpeechF + 1));
                }

                inSpeech = false;
                activeCount = 0;
                silenceRun = 0;
            }
            else if (hitHardMax)
            {
                // 在末尾 4 秒窗口中找能量最低点作为切分点，尽量避免从字词正中间截断
                var searchWindow = Math.Min(200, Math.Max(10, currentLen / 4));
                var searchStart = Math.Max(segStartF + minSpeechFrames, f - searchWindow);
                var splitF = f;
                var minEnergy = float.MaxValue;
                for (var k = searchStart; k <= f; k++)
                {
                    if (rms[k] < minEnergy)
                    {
                        minEnergy = rms[k];
                        splitF = k;
                    }
                }

                if (activeCount >= minSpeechFrames)
                {
                    rawSegments.Add((segStartF, Math.Max(segStartF + 1, splitF)));
                }

                // 若切分点之后仍有剩余帧，从 splitF 继续衔接下一段
                if (splitF < f)
                {
                    segStartF = splitF;
                    lastSpeechF = f;
                    activeCount = 0;
                    for (var k = segStartF; k <= f; k++)
                    {
                        if (rms[k] >= threshold)
                        {
                            activeCount++;
                            lastSpeechF = k;
                        }
                    }

                    inSpeech = activeCount > 0;
                    silenceRun = inSpeech ? f - lastSpeechF : 0;
                }
                else
                {
                    inSpeech = false;
                    activeCount = 0;
                    silenceRun = 0;
                }
            }
        }

        if (inSpeech && activeCount >= minSpeechFrames)
        {
            rawSegments.Add((segStartF, lastSpeechF + 1));
        }

        if (rawSegments.Count == 0)
        {
            return [];
        }

        // 添加前后缓冲帧并避免相邻片段重叠（但不超过最大时长限制）
        var result = new List<SpeechSegmentRange>(rawSegments.Count);
        var maxSampleLen = (int)Math.Round(maxSegmentSeconds * sampleRate);

        foreach (var (sF, eF) in rawSegments)
        {
            var paddedStart = Math.Max(0, (sF - prePadFrames) * frameSize);
            var paddedEnd = Math.Min(monoSamples.Length, (eF + postPadFrames) * frameSize);

            if (result.Count > 0)
            {
                var prev = result[^1];
                if (paddedStart < prev.EndFrame)
                {
                    if (paddedEnd - prev.StartFrame <= maxSampleLen)
                    {
                        result[^1] = new SpeechSegmentRange(prev.StartFrame, Math.Max(prev.EndFrame, paddedEnd));
                        continue;
                    }

                    // 超出单段上限时在中点处无重叠衔接
                    var mid = (prev.EndFrame + paddedStart) / 2;
                    result[^1] = new SpeechSegmentRange(prev.StartFrame, Math.Max(prev.StartFrame + 1, mid));
                    paddedStart = mid;
                }
            }

            if (paddedEnd > paddedStart)
            {
                result.Add(new SpeechSegmentRange(paddedStart, paddedEnd));
            }
        }

        return result;
    }
}
