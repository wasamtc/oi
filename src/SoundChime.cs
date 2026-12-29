using System;
using System.IO;
using System.Media;
using System.Threading.Tasks;

namespace OiApp
{
    public static class SoundChime
    {
        private static readonly byte[] DoneWav = BuildTwoToneChime(783.99, 1046.50, 0.11, 0.17, 0.16);
        private static readonly byte[] AttentionWav = BuildTwoToneChime(880.00, 1174.66, 0.10, 0.16, 0.20);
        private static readonly object _throttleLock = new object();
        private static readonly object _playLock = new object();
        private static DateTime _lastPlayedUtc = DateTime.MinValue;

        public static void PlayDone(bool muted)
        {
            if (muted) return;
            PlayBytes(DoneWav);
        }

        public static void PlayAttention(bool muted)
        {
            if (muted) return;
            PlayBytes(AttentionWav);
        }

        private static void PlayBytes(byte[] wav)
        {
            DateTime now = DateTime.UtcNow;
            lock (_throttleLock)
            {
                if ((now - _lastPlayedUtc).TotalMilliseconds < 1200) return;
                _lastPlayedUtc = now;
            }

            // Use PlaySync on a background worker so the WAV buffer stays pinned & alive
            // for the entire ~300ms winmm playback duration without blocking the UI thread.
            Task.Run(() =>
            {
                lock (_playLock)
                {
                    try
                    {
                        using (var ms = new MemoryStream(wav, false))
                        using (var player = new SoundPlayer(ms))
                        {
                            player.PlaySync();
                        }
                    }
                    catch { }
                }
            });
        }

        private static byte[] BuildTwoToneChime(double freq1, double freq2, double dur1Sec, double dur2Sec, double volume)
        {
            int sampleRate = 22050;
            int n1 = (int)(sampleRate * dur1Sec);
            int gap = (int)(sampleRate * 0.025);
            int n2 = (int)(sampleRate * dur2Sec);
            int totalSamples = n1 + gap + n2;

            short[] samples = new short[totalSamples];

            for (int i = 0; i < n1; i++)
            {
                double t = (double)i / sampleRate;
                double attack = Math.Min(1.0, i / (sampleRate * 0.008));
                double decay = Math.Exp(-t * 18.0);
                double wave = Math.Sin(2.0 * Math.PI * freq1 * t) * 0.85
                            + Math.Sin(2.0 * Math.PI * freq1 * 2.0 * t) * 0.15;
                samples[i] = (short)(wave * attack * decay * volume * short.MaxValue);
            }

            int offset = n1 + gap;
            for (int i = 0; i < n2; i++)
            {
                double t = (double)i / sampleRate;
                double attack = Math.Min(1.0, i / (sampleRate * 0.008));
                double decay = Math.Exp(-t * 12.0);
                double wave = Math.Sin(2.0 * Math.PI * freq2 * t) * 0.85
                            + Math.Sin(2.0 * Math.PI * freq2 * 2.0 * t) * 0.15;
                samples[offset + i] = (short)(wave * attack * decay * volume * short.MaxValue);
            }

            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                int dataBytes = totalSamples * 2;
                bw.Write(new char[] { 'R', 'I', 'F', 'F' });
                bw.Write(36 + dataBytes);
                bw.Write(new char[] { 'W', 'A', 'V', 'E' });
                bw.Write(new char[] { 'f', 'm', 't', ' ' });
                bw.Write(16);
                bw.Write((short)1);
                bw.Write((short)1);
                bw.Write(sampleRate);
                bw.Write(sampleRate * 2);
                bw.Write((short)2);
                bw.Write((short)16);
                bw.Write(new char[] { 'd', 'a', 't', 'a' });
                bw.Write(dataBytes);
                for (int i = 0; i < totalSamples; i++) bw.Write(samples[i]);
                return ms.ToArray();
            }
        }
    }
}
