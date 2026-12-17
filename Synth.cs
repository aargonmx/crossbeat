using Godot;
using System;
using System.Collections.Generic;

// Live synth: sounds are booked at exact times on its sample clock, which the game also runs on.
public sealed class Synth
{
    public const int Rate = 44100;
    public float Volume = 1;

    readonly AudioStreamPlayer player;
    AudioStreamGeneratorPlayback playback;
    readonly List<Voice> voices = new();
    long written;
    int capacity = -1;
    double lastClock;
    uint seed = 2463534242;

    public Synth(AudioStreamPlayer player)
    {
        this.player = player;
        player.Stream = new AudioStreamGenerator { MixRate = Rate, BufferLength = 0.025f };   // ~2048 frames: Godot rounds the ring buffer up to a power of two
        player.Play();
        playback = (AudioStreamGeneratorPlayback)player.GetStreamPlayback();
    }

    // What the player is hearing now: consumed frames + time since the last mix - output latency.
    public double Clock
    {
        get
        {
            if (capacity < 0) return 0;
            long consumed = written - (capacity - playback.GetFramesAvailable());
            double t = (double)consumed / Rate + AudioServer.GetTimeSinceLastMix() - AudioServer.GetOutputLatency();
            return lastClock = Math.Max(lastClock, Math.Min(t, (double)written / Rate));
        }
    }

    public void Fill(Action<double> book)
    {
        int n = playback.GetFramesAvailable();
        if (capacity < 0) capacity = n;                               // first call: buffer is empty, so this is its size
        if (n <= 0) return;
        book?.Invoke((double)(written + n) / Rate);
        var mix = new float[n];
        for (int k = voices.Count - 1; k >= 0; k--)
            if (voices[k].Render(mix, written, this)) voices.RemoveAt(k);
        var frames = new Vector2[n];
        for (int i = 0; i < n; i++) { float v = MathF.Tanh(mix[i] * Volume); frames[i] = new Vector2(v, v); }   // tanh: soft clip
        playback.PushBuffer(frames);
        written += n;
    }

    // Paused, the clock freezes. Resuming drops every sound booked before the pause.
    public void Pause() => player.Stop();
    public void Resume()
    {
        voices.Clear();
        player.Play();
        playback = (AudioStreamGeneratorPlayback)player.GetStreamPlayback();
    }

    public void Kick(double t) => Add(new Voice(Kind.Kick, t, 0.2, 0.9));
    public void Hiss(double t, double highpass, double peak, double dur) => Add(new Voice(Kind.Noise, t, dur, peak) { Filter = Biquad.HighPass(highpass) });
    public object Tone(double t, double freq, Wave wave, double peak, double dur, double lowpass) =>
        Add(new Voice(Kind.Tone, t, dur, peak) { Freq = freq, Wave = wave, Filter = Biquad.LowPass(lowpass) });

    // stops a booked sound; whatever of it is already in the output buffer still plays
    public void Cancel(object v)
    {
        if (v is Voice voice) voices.Remove(voice);
    }

    Voice Add(Voice v)
    {
        v.Start = Math.Max((long)Math.Round(v.StartTime * Rate), written);   // a time already rendered plays right away
        v.Length = (long)(v.Dur * Rate);
        voices.Add(v);
        return v;
    }

    float Noise() { seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5; return seed / (float)uint.MaxValue * 2 - 1; }

    public enum Wave { Saw, Square, Triangle }
    enum Kind { Kick, Noise, Tone }

    sealed class Voice
    {
        public readonly Kind Kind;
        public readonly double StartTime, Dur;
        public long Start, Length;
        public double Freq;
        public Wave Wave;
        public Biquad Filter;
        double env, decay, phase;

        public Voice(Kind kind, double t, double dur, double peak)
        {
            Kind = kind; StartTime = t; Dur = dur;
            env = peak;
            decay = Math.Pow(0.001 / peak, 1.0 / (dur * Rate));
        }

        public bool Render(float[] mix, long chunkStart, Synth synth)
        {
            long from = Math.Max(Start, chunkStart), to = Math.Min(Start + Length, chunkStart + mix.Length);
            for (long i = from; i < to; i++)
            {
                double x;
                switch (Kind)
                {
                    case Kind.Kick:                                   // pitch dives 150 -> 40 Hz
                        double tk = Math.Min((double)(i - Start) / Rate, 0.12);
                        phase += 150 * Math.Pow(40.0 / 150, tk / 0.12) / Rate;
                        x = Math.Sin(phase * Math.Tau);
                        break;
                    case Kind.Noise:
                        x = Filter.Run(synth.Noise());
                        break;
                    default:
                        phase += Freq / Rate;
                        double p = phase - Math.Floor(phase);
                        x = Wave switch
                        {
                            Wave.Saw => 2 * p - 1,
                            Wave.Square => p < 0.5 ? 1 : -1,
                            _ => 4 * Math.Abs(p - 0.5) - 1,
                        };
                        x = Filter.Run(x);
                        break;
                }
                mix[i - chunkStart] += (float)(x * env);
                env *= decay;
            }
            return Start + Length <= chunkStart + mix.Length;
        }
    }

    // RBJ biquad, Q = 1
    sealed class Biquad
    {
        double b0, b1, b2, a1, a2, x1, x2, y1, y2;

        public static Biquad LowPass(double f) => Make(f, false);
        public static Biquad HighPass(double f) => Make(f, true);

        static Biquad Make(double f, bool high)
        {
            double w = Math.Tau * Math.Min(f, Rate * 0.45) / Rate, c = Math.Cos(w), a = Math.Sin(w) / 2;
            double a0 = 1 + a;
            var q = new Biquad { a1 = -2 * c / a0, a2 = (1 - a) / a0 };
            if (high) { q.b0 = (1 + c) / 2 / a0; q.b1 = -(1 + c) / a0; q.b2 = q.b0; }
            else { q.b0 = (1 - c) / 2 / a0; q.b1 = (1 - c) / a0; q.b2 = q.b0; }
            return q;
        }

        public double Run(double x)
        {
            double y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
            x2 = x1; x1 = x; y2 = y1; y1 = y;
            return y;
        }
    }
}
