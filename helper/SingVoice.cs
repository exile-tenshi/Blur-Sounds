// v2.7.2 Real-time autotune singing voice & studio vocal polish chain.
// Pure C# DSP at 48 kHz mono, zero per-block heap allocations, ~27 ms algorithmic latency.
// Pipeline: HPF -> singing-safe soft downward expander -> YIN pitch tracker (octave-error rejection, dropout bridging, V/UV)
// -> Krumhansl-Schmuckler auto key detector -> scale quantizer (Time 0..200 ms + Flex 0..100%) -> sample-accurate formant-preserving TD-PSOLA
// -> de-esser -> studio EQ -> slow automatic vocal leveler -> soft-knee vocal compressor
// -> subtle analog warmth -> 6-comb 3-allpass lush studio plate reverb (& optional delay) -> clean output limiter.
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Bsp;

public sealed class SingConfig
{
    public string Preset = "snap"; // snap | natural | pop | ballad
    public string Scale = "auto"; // auto | chromatic | major | minor | majPent | minPent | blues | harmMinor
    public int Key = 0; // 0=C .. 11=B
    public double Strength = 1.0; // 0..1 pitch correction amount
    public double RetuneMs = 12; // 0..200 ms Time (glide speed; 0-25 ms = hard snap, 150-200 ms = organic)
    public double Humanize = 0.0; // 0..1 Flex (0 = dead-flat lock, higher = organic variation & vibrato)
    public double Reverb = 0.62; // 0..1 studio plate reverb amount
    public double Polish = 0.95; // 0..1 studio EQ + auto-level + comp + de-ess + warmth
    public double UserHz = 0; // optional calibrated speaking pitch from VoiceCalib
    public double GateDb = double.NaN; // optional calibrated noise floor threshold from VoiceCalib

    public static SingConfig From(JsonNode s, double userHz = 0, double gateDb = double.NaN)
    {
        var c = new SingConfig { UserHz = userHz, GateDb = gateDb };
        if (s == null) return c;
        c.Preset = ((string)s["preset"] ?? "snap").ToLowerInvariant();
        ApplyPresetDefaults(c);
        if (s["scale"] != null) c.Scale = ((string)s["scale"] ?? c.Scale).ToLowerInvariant();
        if (s["key"] != null) c.Key = Math.Clamp((int?)s["key"] ?? 0, 0, 11);
        if (s["strength"] != null) c.Strength = Math.Clamp((double?)s["strength"] ?? c.Strength, 0, 1);
        if (s["retuneMs"] != null) c.RetuneMs = Math.Clamp((double?)s["retuneMs"] ?? c.RetuneMs, 0, 200);
        if (s["humanize"] != null) c.Humanize = Math.Clamp((double?)s["humanize"] ?? c.Humanize, 0, 1);
        if (s["reverb"] != null) c.Reverb = Math.Clamp((double?)s["reverb"] ?? c.Reverb, 0, 1);
        if (s["polish"] != null) c.Polish = Math.Clamp((double?)s["polish"] ?? c.Polish, 0, 1);
        if (s["gateDb"] is JsonValue gv && gv.TryGetValue<double>(out var gd)) c.GateDb = Math.Clamp(gd, -90, -10);
        return c;
    }

    static void ApplyPresetDefaults(SingConfig c)
    {
        switch (c.Preset)
        {
            case "natural":
                c.Scale = "chromatic";
                c.Strength = 0.90; c.RetuneMs = 18; c.Humanize = 0.28; c.Reverb = 0.28; c.Polish = 0.85; break;
            case "pop":
                c.Scale = "chromatic";
                c.Strength = 0.98; c.RetuneMs = 4; c.Humanize = 0.03; c.Reverb = 0.34; c.Polish = 0.92; break;
            case "ballad":
                c.Scale = "chromatic";
                c.Strength = 0.86; c.RetuneMs = 26; c.Humanize = 0.36; c.Reverb = 0.58; c.Polish = 0.85; break;
            default: // "snap" (Studio Snap)
                c.Preset = "snap";
                c.Scale = "auto";
                c.Strength = 1.00; c.RetuneMs = 12; c.Humanize = 0.00; c.Reverb = 0.62; c.Polish = 0.95; break;
        }
    }
}

public sealed class SingVoice
{
    const int Fs = 48000;
    // Latency budget: Look (576 = 12 ms) + MaxGh (672 = 14 ms, covers down to 71.4 Hz) + 48 (1 ms) = 1296 samples = 27.0 ms.
    const int Look = 576, MaxGh = 672, Delay = Look + MaxGh + 48;
    const int Cap = 1 << 16, Mask = Cap - 1;
    const int Hop48 = 240; // 5 ms pitch analysis hop
    const int YinWin = 512, YinMinLag = 16, YinMaxLag = 228; // @16 kHz: 70.2 Hz .. 1000 Hz

    public const int DelaySamples = Delay;
    public double LatencyMs => Delay * 1000.0 / Fs;
    public double InHz { get; private set; }
    public double OutHz { get; private set; }
    public double Shift { get; private set; }
    public double InCents { get; private set; } // live signed cents offset from target note (-50..+50)
    public double CpuMs { get; private set; }
    public string TargetNote { get; private set; } = "";
    public string DetectedKey { get; private set; } = "";

    static readonly string[] NoteNames = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };

    // Krumhansl-Kessler tonal hierarchy profiles (zero-mean unit-norm) for accurate real-time auto key detection
    static readonly double[] KsMaj = NormalizeProfile(new[] { 6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88 });
    static readonly double[] KsMin = NormalizeProfile(new[] { 6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17 });
    static double[] NormalizeProfile(double[] p)
    {
        double mean = 0; for (int i = 0; i < 12; i++) mean += p[i]; mean /= 12.0;
        double norm = 0; var o = new double[12];
        for (int i = 0; i < 12; i++) { o[i] = p[i] - mean; norm += o[i] * o[i]; }
        norm = Math.Sqrt(norm);
        for (int i = 0; i < 12; i++) o[i] /= norm;
        return o;
    }

    // Ring buffers for TD-PSOLA (all pre-allocated)
    readonly float[] x = new float[Cap];
    readonly float[] xlp = new float[Cap]; // ~700 Hz low-passed input for robust glottal peak picking
    readonly float[] acc = new float[Cap];
    readonly float[] wsum = new float[Cap];
    readonly float[] f0Ring = new float[Cap / Hop48];
    readonly float[] shiftRing = new float[Cap / Hop48]; // sample-aligned shift per 5 ms hop
    readonly float[] dec = new float[YinWin];
    readonly double[] cmndf = new double[YinMaxLag + 2];
    readonly float[] med3 = new float[3];
    int medCount;

    long inEnd, f0Done, ma;
    double tsExact;
    float lpState;

    // Pitch tracking / quantization state
    double lastVoicedHz;
    double prevMidi = double.NaN;
    int rawUnvoiced;
    int unvoicedFrames;
    bool wasUnvoiced = true;
    double lockedMidi = double.NaN;
    double centerMidi = double.NaN;
    double noteAge;
    double curShift;
    float voicedMix;
    readonly double[] pcHist = new double[12];
    double pcTotal;
    int autoKey = 0;
    bool autoMinor = false;
    bool autoLocked = false;
    double autoLockCorr = 0;

    // Configuration (zero-alloc change detection)
    SingConfig cfg = new();
    string lastPreset;
    double lastPolish = -1, lastUserHz = -1;

    // Singing-safe soft downward expander (pre-PSOLA & pre-compression)
    double expEnv;
    double expGain = 1.0;
    int expHold;

    // Studio vocal polish chain (pre-allocated)
    readonly Biquad hpf = new();
    readonly Biquad eqMud = new();
    readonly Biquad eqPres = new();
    readonly Biquad eqAir = new();
    double deessSibEnv, deessFullEnv;
    double agcEnv = 0.08;
    double agcGain = 1.0;
    double compEnv;
    double dcX1, dcY1;
    double limEnv;

    // Dense 6-comb 3-allpass studio plate reverb + pre-delay + wet HPF/LPF
    readonly float[] preDelay = new float[1056]; // 22 ms pre-delay for wide upfront vocal separation
    int prePos;
    readonly float[][] combBuf;
    readonly int[] combPos;
    readonly float[] combLp;
    readonly float[][] apBuf;
    readonly int[] apPos;
    readonly Biquad revHpf = new();
    readonly Biquad revLpf = new();

    // Subtle vocal delay (~140 ms, band-limited; disabled on "snap" preset for pure lush reverb)
    readonly float[] dlyBuf = new float[6720];
    int dlyPos;
    readonly Biquad dlyHpf = new();
    readonly Biquad dlyLpf = new();

    readonly Stopwatch sw = new();

    public SingVoice()
    {
        int[] combLens = { 1557, 1617, 1491, 1422, 1277, 1356 };
        combBuf = new float[combLens.Length][];
        combPos = new int[combLens.Length];
        combLp = new float[combLens.Length];
        for (int i = 0; i < combLens.Length; i++) combBuf[i] = new float[combLens[i]];

        int[] apLens = { 225, 556, 441 };
        apBuf = new float[apLens.Length][];
        apPos = new int[apLens.Length];
        for (int i = 0; i < apLens.Length; i++) apBuf[i] = new float[apLens[i]];

        InitBandpass(6800, 1.8);
        revHpf.Set("lowcut", 280, 0, 0.707, Fs);
        revLpf.Set("highcut", 6800, 0, 0.707, Fs);
        dlyHpf.Set("lowcut", 350, 0, 0.707, Fs);
        dlyLpf.Set("highcut", 3600, 0, 0.707, Fs);
        ConfigurePolish();
    }

    // Manual 2nd-order bandpass for de-esser sidechain (zero-alloc)
    double bpB0, bpB1, bpB2, bpA1, bpA2, bpX1, bpX2, bpY1, bpY2;
    void InitBandpass(double freq, double q)
    {
        double w = 2 * Math.PI * freq / Fs, cs = Math.Cos(w), sn = Math.Sin(w), al = sn / (2 * q);
        double a0 = 1 + al;
        bpB0 = al / a0; bpB1 = 0; bpB2 = -al / a0; bpA1 = (-2 * cs) / a0; bpA2 = (1 - al) / a0;
    }

    public void Set(SingConfig c)
    {
        cfg = c ?? new SingConfig();
        ConfigurePolish();
    }

    void ConfigurePolish()
    {
        if (cfg.Preset == lastPreset && Math.Abs(cfg.Polish - lastPolish) < 1e-4 && Math.Abs(cfg.UserHz - lastUserHz) < 0.5)
            return;
        lastPreset = cfg.Preset;
        lastPolish = cfg.Polish;
        lastUserHz = cfg.UserHz;
        double p = cfg.Polish;
        double hpfHz = cfg.UserHz > 70 ? Math.Clamp(cfg.UserHz * 0.55, 65, 95) : 80;
        double mudHz = cfg.UserHz > 70 ? Math.Clamp(cfg.UserHz * 2.2, 220, 320) : 275;
        bool isSnap = cfg.Preset == "snap";
        double mudDb = isSnap ? -3.0 : cfg.Preset == "pop" ? -2.4 : cfg.Preset == "ballad" ? -1.6 : -2.0;
        double presDb = isSnap ? 3.8 : cfg.Preset == "pop" ? 3.2 : cfg.Preset == "ballad" ? 1.9 : 2.5;
        double airDb = isSnap ? 3.4 : cfg.Preset == "pop" ? 2.6 : cfg.Preset == "ballad" ? 2.2 : 2.0;
        hpf.Set("lowcut", hpfHz, 0, 0.707, Fs);
        eqMud.Set("peak", mudHz, mudDb * p, 1.15, Fs);
        eqPres.Set("peak", 3200, presDb * p, 0.9, Fs);
        eqAir.Set("highshelf", 10500, airDb * p, 0.707, Fs);
    }

    public void Reset()
    {
        Array.Clear(x); Array.Clear(xlp); Array.Clear(acc); Array.Clear(wsum);
        Array.Clear(f0Ring); Array.Clear(shiftRing);
        inEnd = f0Done = ma = 0; tsExact = 0; lpState = 0;
        lastVoicedHz = 0; prevMidi = double.NaN; rawUnvoiced = 0; unvoicedFrames = 0; wasUnvoiced = true;
        lockedMidi = centerMidi = double.NaN; noteAge = 0;
        curShift = 0; InCents = 0; voicedMix = 0; medCount = 0;
        Array.Clear(pcHist); pcTotal = 0; autoLocked = false; autoLockCorr = 0; DetectedKey = "";
        expEnv = 0; expGain = 1.0; expHold = 0;
        deessSibEnv = deessFullEnv = compEnv = limEnv = dcX1 = dcY1 = 0;
        agcEnv = 0.08; agcGain = 1.0;
        bpX1 = bpX2 = bpY1 = bpY2 = 0;
        Array.Clear(preDelay); prePos = 0;
        for (int i = 0; i < combBuf.Length; i++) { Array.Clear(combBuf[i]); combPos[i] = 0; combLp[i] = 0; }
        for (int i = 0; i < apBuf.Length; i++) { Array.Clear(apBuf[i]); apPos[i] = 0; }
        Array.Clear(dlyBuf); dlyPos = 0;
    }

    public void Process(float[] mono, int n)
    {
        sw.Restart();
        // 1. Pre-HPF + singing-safe soft downward expander + write into PSOLA ring buffer
        const float lpAlpha = 0.088f; // ~700 Hz @ 48 kHz
        double expThreshDb = !double.IsNaN(cfg.GateDb) ? Math.Clamp(cfg.GateDb - 4.0, -68.0, -34.0) : -52.0;
        const double expEnvAtk = 0.0042;
        const double expEnvRel = 0.00010;
        const double expGainAtk = 0.0042;
        const double expGainRel = 0.00008;
        const int expHoldSamples = 5760;

        for (int i = 0; i < n; i++)
        {
            float s = mono[i];
            if (!float.IsFinite(s)) s = 0;
            s = hpf.Process(s, 0);

            double absIn = Math.Abs(s);
            expEnv += (absIn - expEnv) * (absIn > expEnv ? expEnvAtk : expEnvRel);
            double envDb = 20.0 * Math.Log10(expEnv + 1e-9);
            double targetExp;
            if (envDb >= expThreshDb)
            {
                expHold = expHoldSamples;
                targetExp = 1.0;
            }
            else if (expHold > 0)
            {
                expHold--;
                targetExp = 1.0;
            }
            else
            {
                double below = expThreshDb - envDb;
                double cutDb = Math.Min(18.0, below * 1.5);
                targetExp = Db.ToLin(-cutDb);
            }
            expGain += (targetExp - expGain) * (targetExp > expGain ? expGainAtk : expGainRel);
            s = (float)(s * expGain);

            long idx = (inEnd + i) & Mask;
            x[idx] = s;
            lpState += lpAlpha * (s - lpState);
            xlp[idx] = lpState;
        }
        inEnd += n;

        // 2. Pitch tracking at 5 ms hops (240 samples @ 48 kHz), centered on the frame.
        while ((f0Done + 1) * Hop48 + 768 <= inEnd)
        {
            long center = f0Done * Hop48 + Hop48 / 2;
            long start48 = center - (YinWin / 2) * 3;
            for (int i = 0; i < YinWin; i++)
            {
                long j = start48 + i * 3;
                if (j < 2) dec[i] = 0;
                else
                {
                    dec[i] = 0.1f * x[(j - 2) & Mask] + 0.2f * x[(j - 1) & Mask] + 0.4f * x[j & Mask]
                           + 0.2f * x[(j + 1) & Mask] + 0.1f * x[(j + 2) & Mask];
                }
            }
            float rawHz = DetectPitchYin();
            float bridgedHz;
            if (rawHz > 0)
            {
                rawUnvoiced = 0;
                bridgedHz = Median3(rawHz);
            }
            else if (lastVoicedHz > 0 && rawUnvoiced < 2)
            {
                rawUnvoiced++;
                bridgedHz = (float)lastVoicedHz;
            }
            else
            {
                rawUnvoiced++;
                medCount = 0;
                bridgedHz = 0;
            }

            UpdateQuantizer(bridgedHz);
            long ringIdx = f0Done % f0Ring.Length;
            f0Ring[ringIdx] = bridgedHz;
            shiftRing[ringIdx] = (float)curShift;
            f0Done++;
        }

        // 3. True pitch-mark TD-PSOLA synthesis (formant-preserving, fr = 1.0)
        long synthLimit = inEnd - Look;
        while (tsExact < synthLimit)
        {
            long ts = (long)Math.Round(tsExact);
            float f0 = PitchAt(ts);
            bool voiced = f0 > 0;
            if (voiced)
            {
                double pa = Math.Clamp(Fs / f0, 48.0, MaxGh);
                if (ma < ts - pa * 1.5 || ma > ts + pa * 1.5)
                {
                    ma = FindPeakNear(ts, (int)Math.Max(12, pa * 0.45));
                }
                else
                {
                    while (ma + pa * 0.55 < ts)
                    {
                        long cand = ma + (long)Math.Round(pa);
                        ma = FindPeakNear(cand, (int)Math.Max(8, pa * 0.20));
                    }
                }
                double sh = ShiftAt(ts);
                double pf = Math.Pow(2.0, sh / 12.0);
                double ps = pa / pf;
                int gh = Math.Min(MaxGh, Math.Max(24, (int)Math.Ceiling(Math.Max(pa, ps * 1.02))));
                double invGh = Math.PI / gh;
                for (int j = -gh; j <= gh; j++)
                {
                    float w = (float)(0.5 + 0.5 * Math.Cos(j * invGh));
                    long o = (ts + j) & Mask;
                    float v = x[(ma + j) & Mask];
                    acc[o] += v * w;
                    wsum[o] += w;
                }
                tsExact += Math.Max(24.0, ps);
            }
            else
            {
                tsExact += 240.0;
                ma = ts;
            }
        }

        // 4. Emit delay-aligned samples with click-free V/UV crossfade + studio vocal polish chain
        long want0 = inEnd - n - Delay;
        long ready = (long)Math.Floor(tsExact) - MaxGh - 1;
        double polish = cfg.Polish;
        bool isSnap = cfg.Preset == "snap";
        bool isPop = cfg.Preset == "pop";
        bool isBallad = cfg.Preset == "ballad";

        // Slow automatic vocal leveler parameters
        const double agcTarget = 0.20;
        const double agcEnvAtk = 0.000083;
        const double agcEnvRel = 0.000026;
        const double agcGainAtk = 0.000115;
        const double agcGainRel = 0.000046;

        // Compressor parameters (tight, upfront studio compression on "snap")
        double compThreshDb = isSnap ? -20.0 : isPop ? -18.5 : isBallad ? -17.5 : -18.0;
        double compRatio = isSnap ? 4.2 : isPop ? 3.4 : isBallad ? 2.6 : 2.8;
        double compMakeup = Db.ToLin((isSnap ? 4.4 : isPop ? 3.8 : isBallad ? 3.0 : 3.3) * polish);
        const double compAtk = 0.00208;
        const double compRel = 0.000198;
        const double kneeDb = 6.0;

        // Reverb & delay parameters ("snap": lush long-tail plate, zero distinct delay repeats)
        float revWet = (float)(cfg.Reverb * (isSnap ? 0.42 : isBallad ? 0.34 : isPop ? 0.26 : 0.24));
        float revFb = isSnap ? 0.875f : isBallad ? 0.84f : isPop ? 0.73f : 0.76f;
        float revDamp = isSnap ? 0.24f : isBallad ? 0.30f : isPop ? 0.22f : 0.26f;
        float dlyWet = isSnap ? 0f : (float)(cfg.Reverb * (isBallad ? 0.13 : isPop ? 0.09 : 0.07));
        float dlyFb = isBallad ? 0.25f : 0.17f;

        for (int i = 0; i < n; i++)
        {
            long t = want0 + i;
            float s;
            if (t < 0)
            {
                s = 0;
            }
            else
            {
                float dryS = x[t & Mask];
                bool frameVoiced = PitchAt(t) > 0 && Math.Abs(ShiftAt(t)) > 0.003f;
                float targetMix = frameVoiced ? 1f : 0f;
                voicedMix += (targetMix - voicedMix) * 0.0045f;
                if (t < ready)
                {
                    float ws = wsum[t & Mask];
                    float a = acc[t & Mask];
                    acc[t & Mask] = 0; wsum[t & Mask] = 0;
                    float wetS;
                    if (ws >= 0.5f) wetS = a / ws;
                    else if (ws > 1e-4f) { float b = ws * 2f; wetS = (a / ws) * b + dryS * (1f - b); }
                    else wetS = dryS;
                    s = dryS * (1f - voicedMix) + wetS * voicedMix;
                }
                else
                {
                    s = dryS;
                }
            }

            // 4a. Split-band De-Esser
            if (polish > 0.01)
            {
                double bp = bpB0 * s + bpB1 * bpX1 + bpB2 * bpX2 - bpA1 * bpY1 - bpA2 * bpY2;
                bpX2 = bpX1; bpX1 = s; bpY2 = bpY1; bpY1 = bp;
                double aBp = Math.Abs(bp), aFull = Math.Abs(s);
                deessSibEnv += (aBp - deessSibEnv) * (aBp > deessSibEnv ? 0.015 : 0.0006);
                deessFullEnv += (aFull - deessFullEnv) * (aFull > deessFullEnv ? 0.015 : 0.0006);
                if (deessSibEnv > 0.012 && deessSibEnv > deessFullEnv * 0.28)
                {
                    double excess = Math.Clamp((deessSibEnv / (deessFullEnv + 1e-6) - 0.28) * 2.2, 0, 0.55) * polish;
                    s -= (float)(bp * excess);
                }
            }

            // 4b. Flattering Studio Vocal EQ
            if (polish > 0.01)
            {
                s = eqMud.Process(s, 0);
                s = eqPres.Process(s, 0);
                s = eqAir.Process(s, 0);
            }

            // 4c. Slow Automatic Vocal Leveler
            if (polish > 0.01)
            {
                double a = Math.Abs(s);
                if (a > 0.005 && expGain > 0.85)
                {
                    agcEnv += (a - agcEnv) * (a > agcEnv ? agcEnvAtk : agcEnvRel);
                }
                double wantAgc = Math.Clamp(agcTarget / (agcEnv + 1e-5), 0.92, 4.5);
                agcGain += (wantAgc - agcGain) * (wantAgc < agcGain ? agcGainAtk : agcGainRel);
                double appliedAgc = 1.0 + (agcGain - 1.0) * polish;
                s = (float)(s * appliedAgc);
            }

            // 4d. Smooth Soft-Knee Vocal Compressor
            if (polish > 0.01)
            {
                double lvl = Math.Abs(s);
                compEnv += (lvl - compEnv) * (lvl > compEnv ? compAtk : compRel);
                double envDb = 20.0 * Math.Log10(compEnv + 1e-9);
                double over = envDb - compThreshDb;
                double grDb = 0;
                if (over > -kneeDb * 0.5)
                {
                    if (over < kneeDb * 0.5)
                    {
                        double k = over + kneeDb * 0.5;
                        grDb = (1.0 - 1.0 / compRatio) * (k * k) / (2.0 * kneeDb);
                    }
                    else
                    {
                        grDb = over * (1.0 - 1.0 / compRatio);
                    }
                }
                double gain = Db.ToLin(-grDb * polish) * compMakeup;
                s = (float)(s * gain);
            }

            // 4e. Subtle Analog Warmth
            if (polish > 0.01)
            {
                double drive = isSnap ? 1.65 : 1.50;
                double sat = Math.Tanh(s * drive) / drive;
                double dc = sat - dcX1 + 0.998 * dcY1;
                dcX1 = sat; dcY1 = dc;
                double warmMix = (isSnap ? 0.14 : 0.12) * polish;
                s = (float)(s * (1.0 - warmMix) + dc * warmMix);
            }

            // 4f. Dense 6-Comb 3-Allpass Studio Plate Reverb (+ optional delay on non-snap presets)
            if (revWet > 0.001f || dlyWet > 0.001f)
            {
                float revIn = preDelay[prePos];
                preDelay[prePos] = s;
                if (++prePos >= preDelay.Length) prePos = 0;

                float rSum = 0;
                for (int c = 0; c < combBuf.Length; c++)
                {
                    var cb = combBuf[c];
                    int cp = combPos[c];
                    float y = cb[cp];
                    combLp[c] = y * (1f - revDamp) + combLp[c] * revDamp;
                    cb[cp] = revIn + combLp[c] * revFb;
                    if (++cp >= cb.Length) cp = 0;
                    combPos[c] = cp;
                    rSum += y;
                }
                rSum *= (1f / combBuf.Length);
                for (int a = 0; a < apBuf.Length; a++)
                {
                    var ab = apBuf[a];
                    int ap = apPos[a];
                    float bufOut = ab[ap];
                    float v = rSum + bufOut * 0.5f;
                    ab[ap] = v;
                    rSum = bufOut - v * 0.5f;
                    if (++ap >= ab.Length) ap = 0;
                    apPos[a] = ap;
                }
                rSum = revHpf.Process(rSum, 0);
                rSum = revLpf.Process(rSum, 0);

                float dFilt = 0;
                if (dlyWet > 0.001f)
                {
                    float dOut = dlyBuf[dlyPos];
                    dFilt = dlyLpf.Process(dlyHpf.Process(dOut, 0), 0);
                    dlyBuf[dlyPos] = s + dFilt * dlyFb;
                    if (++dlyPos >= dlyBuf.Length) dlyPos = 0;
                }

                s += rSum * revWet + dFilt * dlyWet;
            }

            // 4g. Clean Output Limiter (-1.0 dBFS ceiling, NaN-safe)
            double absS = Math.Abs(s);
            limEnv += (absS - limEnv) * (absS > limEnv ? 0.045 : 0.00035);
            const double ceil = 0.891; // -1.0 dBFS
            if (limEnv > ceil) s = (float)(s * (ceil / limEnv));
            if (!float.IsFinite(s)) s = 0;
            else if (s > 0.96f) s = 0.96f;
            else if (s < -0.96f) s = -0.96f;

            mono[i] = s;
        }

        CpuMs = CpuMs * 0.95 + 0.05 * sw.Elapsed.TotalMilliseconds;
    }

    float PitchAt(long t)
    {
        long fi = t / Hop48;
        if (fi < 0 || fi >= f0Done) fi = Math.Max(0, f0Done - 1);
        return f0Done > 0 ? f0Ring[fi % f0Ring.Length] : 0;
    }

    float ShiftAt(long t)
    {
        long fi = t / Hop48;
        if (fi < 0 || fi >= f0Done) fi = Math.Max(0, f0Done - 1);
        return f0Done > 0 ? shiftRing[fi % shiftRing.Length] : 0;
    }

    long FindPeakNear(long center, int radius)
    {
        long bestPos = center;
        float bestVal = -1e9f;
        long lo = Math.Max(0, center - radius);
        long hi = Math.Min(inEnd - 2, center + radius);
        for (long i = lo; i <= hi; i++)
        {
            float v = xlp[i & Mask];
            if (v > bestVal) { bestVal = v; bestPos = i; }
        }
        return bestPos;
    }

    float Median3(float hz)
    {
        if (hz <= 0) { medCount = 0; return 0; }
        if (medCount < 2) { med3[medCount++] = hz; return hz; }
        float a = med3[0], b = med3[1], c = hz;
        med3[0] = b; med3[1] = c;
        return Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
    }

    float DetectPitchYin()
    {
        double energy = 0;
        int zc = 0;
        for (int i = 0; i < YinWin; i++)
        {
            float v = dec[i];
            energy += v * v;
            if (i > 0 && ((v >= 0) != (dec[i - 1] >= 0))) zc++;
        }
        double rms = Math.Sqrt(energy / YinWin);
        if (rms < 0.0018) return 0;
        if ((double)zc / YinWin > 0.42) return 0;

        int n = YinWin - YinMaxLag;
        double run = 0;
        cmndf[0] = 1.0;
        for (int tau = 1; tau <= YinMaxLag; tau++)
        {
            double diff = 0;
            for (int i = 0; i < n; i++)
            {
                float a = dec[i] - dec[i + tau];
                diff += a * a;
            }
            run += diff;
            cmndf[tau] = run > 1e-12 ? diff * tau / run : 1.0;
        }

        int best = -1;
        for (int tau = YinMinLag; tau < YinMaxLag; tau++)
        {
            if (cmndf[tau] < 0.15)
            {
                while (tau + 1 < YinMaxLag && cmndf[tau + 1] < cmndf[tau]) tau++;
                best = tau;
                break;
            }
        }
        if (best < 0)
        {
            double mn = 1.0;
            for (int tau = YinMinLag; tau < YinMaxLag; tau++)
                if (cmndf[tau] < mn) { mn = cmndf[tau]; best = tau; }
            if (mn > 0.36 || best < YinMinLag) return 0;
        }

        int half = best / 2;
        if (half >= YinMinLag && cmndf[half] < 0.22 && cmndf[half] < cmndf[best] * 1.35)
        {
            while (half > YinMinLag && cmndf[half - 1] < cmndf[half]) half--;
            while (half + 1 < YinMaxLag && cmndf[half + 1] < cmndf[half]) half++;
            best = half;
        }
        if (lastVoicedHz > 0 && unvoicedFrames < 30)
        {
            double candHz = 16000.0 / best;
            double ratio = candHz / lastVoicedHz;
            if (ratio > 1.75 || ratio < 0.57)
            {
                int expectedTau = (int)Math.Round(16000.0 / lastVoicedHz);
                int lo = Math.Max(YinMinLag, (int)(expectedTau * 0.78));
                int hi = Math.Min(YinMaxLag - 1, (int)(expectedTau * 1.28));
                int nearTau = -1; double nearMin = 1.0;
                for (int t = lo; t <= hi; t++)
                    if (cmndf[t] < nearMin) { nearMin = cmndf[t]; nearTau = t; }
                if (nearTau >= YinMinLag && nearMin < 0.26 && !(cmndf[best] < 0.07 && cmndf[best] < nearMin * 0.45))
                    best = nearTau;
            }
        }

        double a0 = cmndf[best - 1], b0 = cmndf[best], c0 = cmndf[best + 1];
        double den = a0 - 2 * b0 + c0;
        double tauInterp = best + (Math.Abs(den) > 1e-12 ? Math.Clamp(0.5 * (a0 - c0) / den, -0.5, 0.5) : 0);
        double hz = 16000.0 / tauInterp;
        return (hz < 70 || hz > 1000) ? 0 : (float)hz;
    }

    static int ScaleMask(string scale) => scale switch
    {
        "major" => (1 << 0) | (1 << 2) | (1 << 4) | (1 << 5) | (1 << 7) | (1 << 9) | (1 << 11),
        "minor" => (1 << 0) | (1 << 2) | (1 << 3) | (1 << 5) | (1 << 7) | (1 << 8) | (1 << 10),
        "majpent" => (1 << 0) | (1 << 2) | (1 << 4) | (1 << 7) | (1 << 9),
        "minpent" => (1 << 0) | (1 << 3) | (1 << 5) | (1 << 7) | (1 << 10),
        "blues" => (1 << 0) | (1 << 3) | (1 << 5) | (1 << 6) | (1 << 7) | (1 << 10),
        "harmminor" => (1 << 0) | (1 << 2) | (1 << 3) | (1 << 5) | (1 << 7) | (1 << 8) | (1 << 11),
        _ => 0xFFF, // chromatic
    };

    void UpdateAutoKey(double midi)
    {
        // Weight stable held notes 2x higher than fast slides, and soft-bin across adjacent pitch classes
        double stabW = (!double.IsNaN(prevMidi) && Math.Abs(midi - prevMidi) < 0.25) ? 2.0 : 0.6;
        prevMidi = midi;

        double mFloor = Math.Floor(midi);
        double frac = midi - mFloor;
        int pc0 = (((int)mFloor) % 12 + 12) % 12;
        int pc1 = (pc0 + 1) % 12;
        for (int i = 0; i < 12; i++) pcHist[i] *= 0.9992;
        pcHist[pc0] += stabW * (1.0 - frac);
        pcHist[pc1] += stabW * frac;
        pcTotal = pcTotal * 0.9992 + stabW;

        if (pcTotal < 75.0) return; // ~0.35-0.5 s of voiced singing before locking

        // Normalize histogram to zero-mean unit-norm for Pearson correlation against Krumhansl-Kessler profiles
        double mean = 0;
        for (int i = 0; i < 12; i++) mean += pcHist[i];
        mean /= 12.0;
        double norm = 0;
        for (int i = 0; i < 12; i++) { double d = pcHist[i] - mean; norm += d * d; }
        norm = Math.Sqrt(norm);
        if (norm < 1e-6) return;

        double bestCorr = -2.0, secondCorr = -2.0;
        int bestKey = 0; bool bestMin = false;
        for (int k = 0; k < 12; k++)
        {
            double cMaj = 0, cMin = 0;
            for (int i = 0; i < 12; i++)
            {
                double v = (pcHist[(k + i) % 12] - mean) / norm;
                cMaj += v * KsMaj[i];
                cMin += v * KsMin[i];
            }
            if (cMaj > bestCorr) { secondCorr = bestCorr; bestCorr = cMaj; bestKey = k; bestMin = false; }
            else if (cMaj > secondCorr) { secondCorr = cMaj; }
            if (cMin > bestCorr) { secondCorr = bestCorr; bestCorr = cMin; bestKey = k; bestMin = true; }
            else if (cMin > secondCorr) { secondCorr = cMin; }
        }

        if (!autoLocked)
        {
            if (bestCorr > 0.35 && (bestCorr - secondCorr) > 0.04)
            {
                autoKey = bestKey; autoMinor = bestMin; autoLocked = true; autoLockCorr = bestCorr;
                DetectedKey = NoteNames[autoKey] + (autoMinor ? " Minor" : " Major");
            }
        }
        else if (bestKey == autoKey && bestMin == autoMinor)
        {
            autoLockCorr = bestCorr;
        }
        else if (bestCorr > 0.45 && bestCorr > autoLockCorr + 0.12)
        {
            // Adapt smoothly if the user switches songs to a clearly different key
            autoKey = bestKey; autoMinor = bestMin; autoLockCorr = bestCorr;
            DetectedKey = NoteNames[autoKey] + (autoMinor ? " Minor" : " Major");
        }
    }

    int ActiveMask(out int root)
    {
        if (cfg.Scale == "auto")
        {
            if (autoLocked) { root = autoKey; return ScaleMask(autoMinor ? "minor" : "major"); }
            root = 0; return 0xFFF; // sensible chromatic fallback until confident (~0.4 s)
        }
        root = cfg.Key;
        return ScaleMask(cfg.Scale);
    }

    void UpdateQuantizer(float hz)
    {
        const double dt = (double)Hop48 / Fs; // 0.005 s
        if (hz <= 0)
        {
            unvoicedFrames++;
            wasUnvoiced = true;
            if (unvoicedFrames > 20) { lockedMidi = double.NaN; centerMidi = double.NaN; prevMidi = double.NaN; noteAge = 0; TargetNote = ""; InCents = 0; }
            if (unvoicedFrames > 6) curShift *= 0.90;
            Shift = curShift;
            return;
        }

        lastVoicedHz = hz;
        unvoicedFrames = 0;
        InHz = hz;
        double midi = 69.0 + 12.0 * Math.Log2(hz / 440.0);
        if (cfg.Scale == "auto") UpdateAutoKey(midi);

        int mask = ActiveMask(out int root);
        int baseNote = (int)Math.Round(midi);
        int candMidi = baseNote;
        double bestDist = 1e9;
        for (int m = baseNote - 4; m <= baseNote + 4; m++)
        {
            int rel = ((m - root) % 12 + 12) % 12;
            if (((mask >> rel) & 1) == 0) continue;
            double d = Math.Abs(midi - m);
            if (d < bestDist) { bestDist = d; candMidi = m; }
        }

        // Tighter hysteresis when Flex (Humanize) is near 0% for crisp stair-step transitions
        double hyst = cfg.Humanize < 0.08 ? 0.06 : 0.12;
        if (double.IsNaN(lockedMidi))
        {
            lockedMidi = candMidi;
            centerMidi = midi;
            noteAge = 0;
        }
        else
        {
            int lRel = (((int)Math.Round(lockedMidi) - root) % 12 + 12) % 12;
            bool lockValid = ((mask >> lRel) & 1) != 0;
            double dLock = Math.Abs(midi - lockedMidi);
            if (!lockValid || dLock > bestDist + hyst)
            {
                lockedMidi = candMidi;
                centerMidi = midi;
                noteAge = 0;
            }
        }

        noteAge += dt;

        // Flex (Humanize): 0% = dead-flat pitch lock; higher Flex lets natural vibrato & expressive micro-variation through
        centerMidi += (midi - centerMidi) * (1.0 - Math.Exp(-dt / 0.11));
        double dev = Math.Clamp(midi - centerMidi, -0.40, 0.40);
        double vibGate = Math.Clamp((noteAge - 0.10) / 0.14, 0.0, 1.0);
        double flexDev = dev * (vibGate * 0.70 + 0.30 * cfg.Humanize);
        double wantMidi = lockedMidi + cfg.Humanize * flexDev;
        double rawShift = Math.Clamp(cfg.Strength * (wantMidi - midi), -4.0, 4.0);

        // Time (RetuneMs, 0..200 ms): 0 ms = instant snap, short = hard robotic, long (150-200 ms) = organic glide
        if (cfg.RetuneMs <= 0.5)
        {
            curShift = rawShift;
            wasUnvoiced = false;
        }
        else if (wasUnvoiced)
        {
            double onsetBlend = Math.Clamp(0.40 + (1.0 - Math.Min(cfg.RetuneMs, 120.0) / 120.0) * 0.60, 0.25, 1.0);
            curShift += (rawShift - curShift) * onsetBlend;
            wasUnvoiced = false;
        }
        else
        {
            double tau = Math.Max(0.001, cfg.RetuneMs / 1000.0);
            double alpha = 1.0 - Math.Exp(-dt / tau);
            curShift += (rawShift - curShift) * alpha;
        }

        Shift = curShift;
        InCents = Math.Clamp((midi - lockedMidi) * 100.0, -50.0, 50.0);
        OutHz = hz * Math.Pow(2.0, curShift / 12.0);
        int nIdx = (((int)Math.Round(lockedMidi)) % 12 + 12) % 12;
        int oct = ((int)Math.Round(lockedMidi) / 12) - 1;
        TargetNote = $"{NoteNames[nIdx]}{oct}";
    }

    // ---------------- offline verification & measurement: --singtest in.wav out.wav [preset|settings.json] ----------------
    public static string Test(string inWav, string outWav, string arg)
    {
        SingConfig c;
        if (!string.IsNullOrEmpty(arg) && File.Exists(arg))
            c = SingConfig.From(JsonNode.Parse(File.ReadAllText(arg)));
        else
            c = SingConfig.From(new JsonObject { ["preset"] = string.IsNullOrEmpty(arg) ? "snap" : arg });

        var x = Wav.ReadMono48(inWav);
        var sv = new SingVoice();
        sv.Set(c);
        var y = new float[x.Length];
        var blk = new float[480];
        var sw = Stopwatch.StartNew();
        int blocks = 0;
        for (int p = 0; p + 480 <= x.Length; p += 480)
        {
            Array.Copy(x, p, blk, 0, 480);
            sv.Process(blk, 480);
            Array.Copy(blk, 0, y, p, 480);
            blocks++;
        }
        double totalMs = sw.Elapsed.TotalMilliseconds;
        Wav.Write(outWav, y, Fs);

        int nans = 0; float peak = 0; float maxJump = 0;
        for (int i = 0; i < y.Length; i++)
        {
            if (!float.IsFinite(y[i])) { nans++; continue; }
            float a = Math.Abs(y[i]); if (a > peak) peak = a;
            if (i > 0) { float j = Math.Abs(y[i] - y[i - 1]); if (j > maxJump) maxJump = j; }
        }
        double errBefore = MeasureCentsError(x, 0);
        double errAfter = MeasureCentsError(y, Delay);
        double avgBlockMs = blocks > 0 ? totalMs / blocks : 0;
        double durSec = x.Length / (double)Fs;
        return $"preset={c.Preset} scale={c.Scale} key={NoteNames[c.Key]} detectedKey=\"{sv.DetectedKey}\" latencyMs={sv.LatencyMs:F1} avgBlockMs={avgBlockMs:F3} cpuPct={avgBlockMs / 10.0 * 100.0:F2}% dur={durSec:F2}s errBeforeCents={errBefore:F1} errAfterCents={errAfter:F1} peakDb={20 * Math.Log10(peak + 1e-9):F1} maxJump={maxJump:F3} nans={nans}";
    }

    static double MeasureCentsError(float[] sig, int skipSamples)
    {
        var yin = new Yin();
        var dec16 = new float[640];
        double sum = 0; int cnt = 0;
        for (int p = skipSamples + 960; p + 1920 < sig.Length; p += 960)
        {
            for (int i = 0; i < 640; i++)
            {
                int j = p - 960 + i * 3;
                dec16[i] = (sig[j] + sig[j + 1] + sig[j + 2]) / 3f;
            }
            float hz = yin.One(dec16, 640);
            if (hz < 75 || hz > 900) continue;
            double midi = 69.0 + 12.0 * Math.Log2(hz / 440.0);
            double cents = Math.Abs(midi - Math.Round(midi)) * 100.0;
            sum += cents; cnt++;
        }
        return cnt > 0 ? sum / cnt : 0;
    }
}
