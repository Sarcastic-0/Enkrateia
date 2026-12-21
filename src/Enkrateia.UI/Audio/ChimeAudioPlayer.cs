using System.IO;
using System.Media;

namespace Enkrateia.UI.Audio;

/// <summary>
/// Synthesizes clean, subtle 16-bit 44.1 kHz PCM WAV harmonic audio chimes in memory and plays them
/// asynchronously so 05:00 and 01:00 break-ending warnings are always audible even in Exclusive Fullscreen games.
/// </summary>
public static class ChimeAudioPlayer
{
    private const int SampleRate = 44100;

    public static void PlayFiveMinuteWarningChime()
    {
        // Gentle two-note ascending chime: C5 (523.25 Hz) -> E5 (659.25 Hz)
        PlayNotesAsync([(523.25, 0.18), (659.25, 0.28)], amplitude: 0.22);
    }

    public static void PlayOneMinuteFinalWarningChime()
    {
        // Crisp three-note final-minute alert: A5 (880 Hz) -> E5 (659.25 Hz) -> A5 (880 Hz)
        PlayNotesAsync([(880.0, 0.14), (659.25, 0.14), (880.0, 0.26)], amplitude: 0.28);
    }

    public static void PlayTransitionChime()
    {
        // Soft single harmonic ping: G5 (783.99 Hz)
        PlayNotesAsync([(783.99, 0.22)], amplitude: 0.18);
    }

    private static void PlayNotesAsync((double FrequencyHz, double DurationSec)[] notes, double amplitude)
    {
        _ = Task.Run(() =>
        {
            try
            {
                byte[] wavBytes = SynthesizeWav(notes, amplitude);
                using var ms = new MemoryStream(wavBytes);
                using var player = new SoundPlayer(ms);
                player.PlaySync();
            }
            catch
            {
                // Ignore if system has no active audio output device connected
            }
        });
    }

    public static byte[] SynthesizeWav((double FrequencyHz, double DurationSec)[] notes, double amplitude)
    {
        int totalSamples = notes.Sum(n => (int)(n.DurationSec * SampleRate));
        int dataByteLength = totalSamples * 2; // 16-bit mono PCM

        using var ms = new MemoryStream(44 + dataByteLength);
        using var bw = new BinaryWriter(ms);

        // RIFF WAVE header
        bw.Write("RIFF"u8);
        bw.Write(36 + dataByteLength);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);                     // PCM chunk size
        bw.Write((short)1);               // AudioFormat = 1 (PCM)
        bw.Write((short)1);               // Channels = 1 (Mono)
        bw.Write(SampleRate);             // SampleRate = 44100
        bw.Write(SampleRate * 2);         // ByteRate
        bw.Write((short)2);               // BlockAlign
        bw.Write((short)16);              // BitsPerSample = 16
        bw.Write("data"u8);
        bw.Write(dataByteLength);

        foreach ((double freq, double durationSec) in notes)
        {
            int noteSamples = (int)(durationSec * SampleRate);
            int attackSamples = Math.Max(1, (int)(0.012 * SampleRate));

            for (int i = 0; i < noteSamples; i++)
            {
                double t = (double)i / SampleRate;
                double attackEnv = i < attackSamples ? (double)i / attackSamples : 1.0;
                double decayEnv = Math.Exp(-4.5 * i / noteSamples);

                // Fundamental + subtle octave overtone for warm chime timbre
                double wave = (0.82 * Math.Sin(2.0 * Math.PI * freq * t)) +
                              (0.18 * Math.Sin(2.0 * Math.PI * (freq * 2.0) * t));
                double sample = wave * amplitude * attackEnv * decayEnv;
                short pcm = (short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue);
                bw.Write(pcm);
            }
        }

        bw.Flush();
        return ms.ToArray();
    }
}
