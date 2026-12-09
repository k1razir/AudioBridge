using System;
using System.Linq;
using System.Threading;
using NAudio.Wave;

namespace AudioBridge;

/// <summary>
/// Буфер між потоком захоплення (пише) і потоком виводу (читає) для ОДНОГО писача й ОДНОГО читача
/// (SPSC), без lock. Годинник виводу в кабель головний: читач сам підлаштовується під писача.
///
/// Як це працює:
///  - Писач лише дописує в кільце й публікує позицію запису. Він нічого не відкидає, окрім аварійного
///    випадку «кільце фізично повне» (читач не працює).
///  - Читач тримає заповненість біля цілі (targetMs) дуже повільною підстройкою швидкості читання
///    (інтерполяція Ерміта, PI-регулятор, не більше ±MaxPpm). Дрейф годинників компенсується
///    розтягуванням часу на соті частки відсотка, а не відкиданням семплів.
///  - Аварійний пропуск (заповненість більша за maxMs): читач стрибає до цілі з crossfade ~5 мс.
///  - Нестача даних: звук плавно згасає (~кілька мс), далі тиша; читання відновлюється, коли
///    накопичено prefill (= ціль), із fade-in ~5 мс. Без жорстких обривів.
///  - Read завжди повертає повний буфер (нестача = тиша/згасання).
/// </summary>
public sealed class SampleFifo : ISampleProvider
{
    private const long ActiveWindowMs = 50;     // джерело «живе», якщо дані були не пізніше цього
    private const long StaleMs = 300;           // залишок менший за prefill без нових даних довше за це відкидаємо
    private const double MaxPpm = 300.0;        // межа підстройки швидкості
    private const double Kp = 150.0;            // ppm на одиницю відносної помилки заповненості
    private const double KiPerSec = 40.0;       // інтегральна частина, ppm/с на одиницю помилки
    private const double SmoothTauSec = 1.5;    // згладжування вимірюваної заповненості
    private const int FadeInMs = 5;
    private const int XfadeMs = 5;
    private const double TailTauSec = 0.0015;   // стала згасання при нестачі

    private readonly float[] _buf;
    private readonly int _ch, _sr;
    private readonly int _cap, _mask;           // ємність у кадрах (степінь 2) і маска
    private readonly int _targetFrames, _maxFrames, _prefillFrames;
    private readonly float _fadeStep;
    private readonly float _tailDecay;
    private readonly int _xTotal;

    // спільні (писач → читач і навпаки)
    private long _writePos;        // пише лише писач
    private long _readPos;         // пише лише читач
    private long _lastWriteTicks;

    // лише читач
    private double _frac;
    private bool _primed;
    private float _gain = 1f;
    private float _tailGain;
    private readonly float[] _last;
    private double _smooth, _integ, _ratio = 1.0;
    private long _xPos;
    private double _xFrac;
    private int _xLeft;

    // лічильники (з будь-якого потоку)
    private long _dropEvents, _droppedFrames, _starveEvents, _starvedFrames, _underruns;
    private double _ratioPpm;

    public WaveFormat WaveFormat { get; }

    /// <summary>Кількість аварійних відкидань (кожне = розрив у звуці). Ідеал: 0.</summary>
    public long DropEvents => Volatile.Read(ref _dropEvents);

    /// <summary>Скільки разів даних не вистачило, поки джерело було активним. Ідеал: 0.</summary>
    public long StarveEvents => Volatile.Read(ref _starveEvents);

    /// <summary>Скільки разів буфер спорожнів (разом із тихими паузами джерела).</summary>
    public long Underruns => Volatile.Read(ref _underruns);

    public long DroppedMs => Volatile.Read(ref _droppedFrames) * 1000 / _sr;
    public long StarvedMs => Volatile.Read(ref _starvedFrames) * 1000 / _sr;

    /// <summary>Поточна підстройка швидкості читання, ppm (додатне = читаємо швидше).</summary>
    public double RatioPpm => Volatile.Read(ref _ratioPpm);

    /// <summary>Згладжена заповненість, мс.</summary>
    public double FillMs => Volatile.Read(ref _smooth) * 1000.0 / _sr;

    public SampleFifo(WaveFormat format, int targetMs, int maxMs)
    {
        WaveFormat = format;
        _ch = format.Channels;
        _sr = format.SampleRate;

        _targetFrames = Math.Max(64, _sr * targetMs / 1000);
        _maxFrames = Math.Max(_targetFrames * 2, _sr * maxMs / 1000);
        _prefillFrames = _targetFrames;

        int cap = 1024;
        while (cap < _maxFrames * 2 + 64) cap <<= 1;
        _cap = cap;
        _mask = cap - 1;
        _buf = new float[cap * _ch];

        _fadeStep = 1f / Math.Max(1, _sr * FadeInMs / 1000);
        _tailDecay = MathF.Exp(-1f / (float)(TailTauSec * _sr));
        _xTotal = Math.Max(1, _sr * XfadeMs / 1000);
        _last = new float[_ch];
        _smooth = _targetFrames;
    }

    // ---------------- писач (потік захоплення) ----------------
    public void Write(ReadOnlySpan<float> data)
    {
        int frames = data.Length / _ch;
        if (frames <= 0) return;

        long w = _writePos;
        long r = Volatile.Read(ref _readPos);
        long free = _cap - (w - r) - 4; // запас під історію інтерполяції

        if (frames > free)
        {
            Interlocked.Increment(ref _dropEvents);
            Interlocked.Add(ref _droppedFrames, frames - Math.Max(0, free));
            frames = (int)Math.Max(0, free);
            if (frames == 0)
            {
                Volatile.Write(ref _lastWriteTicks, Environment.TickCount64);
                return;
            }
        }

        int start = (int)(w & _mask);
        int first = Math.Min(frames, _cap - start);
        data.Slice(0, first * _ch).CopyTo(_buf.AsSpan(start * _ch, first * _ch));
        if (frames > first)
            data.Slice(first * _ch, (frames - first) * _ch).CopyTo(_buf.AsSpan(0, (frames - first) * _ch));

        Volatile.Write(ref _lastWriteTicks, Environment.TickCount64);
        Volatile.Write(ref _writePos, w + frames);
    }

    // ---------------- читач (потік виводу) ----------------
    public int Read(float[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public int Read(Span<float> dest)
    {
        int ch = _ch;
        int frames = dest.Length / ch;
        if (dest.Length > frames * ch) dest.Slice(frames * ch).Clear();
        if (frames == 0) return dest.Length;

        long now = Environment.TickCount64;
        long w = Volatile.Read(ref _writePos);
        long lastW = Volatile.Read(ref _lastWriteTicks);
        bool recentlyActive = now - lastW < ActiveWindowMs;
        long rp = _readPos;

        // --- очікування запасу (prefill) ---
        if (!_primed)
        {
            long avail0 = w - rp;
            if (avail0 >= _prefillFrames)
            {
                _primed = true;
                _frac = 0;
                _gain = 0f;      // fade-in
                _tailGain = 0f;
                _smooth = avail0;
            }
            else
            {
                if (avail0 > 0 && now - lastW > StaleMs)
                {
                    rp = w; // старий залишок після тривалої тиші не відтворюємо
                    Volatile.Write(ref _readPos, rp);
                }
                FillTail(dest, 0, frames);
                return dest.Length;
            }
        }

        // --- аварійний пропуск: занадто багато накопичилось ---
        long avail = w - rp;
        if (avail > _maxFrames)
        {
            long newRp = w - _targetFrames;
            Interlocked.Increment(ref _dropEvents);
            Interlocked.Add(ref _droppedFrames, newRp - rp);
            _xPos = rp;
            _xFrac = _frac;
            _xLeft = _xTotal;
            rp = newRp;
            Volatile.Write(ref _readPos, rp);
            _smooth = _targetFrames;
            avail = w - rp;
        }

        // --- регулятор швидкості (PI за згладженою заповненістю) ---
        double dt = frames / (double)_sr;
        _smooth += (avail - _smooth) * Math.Min(1.0, dt / SmoothTauSec);
        double err = (_smooth - _targetFrames) / _targetFrames;
        _integ = Math.Clamp(_integ + KiPerSec * err * dt, -MaxPpm, MaxPpm);
        double ppm = Math.Clamp(Kp * err + _integ, -MaxPpm, MaxPpm);
        _ratio = 1.0 + ppm * 1e-6;
        Volatile.Write(ref _ratioPpm, ppm);

        // --- відтворення з інтерполяцією ---
        double ratio = _ratio;
        double frac = _frac;
        float gain = _gain;
        int xLeft = _xLeft;
        long xp = _xPos;
        double xfrac = _xFrac;

        int f = 0;
        int o = 0;
        for (; f < frames; f++, o += ch)
        {
            if (w - rp < 3) break; // потрібні кадри rp-1 .. rp+2

            float t = (float)frac;

            float a = 1f;
            float xt = 0f;
            bool xf = xLeft > 0;
            if (xf)
            {
                if (w - xp < 3 || w - xp > _cap - 16)
                {
                    xLeft = 0;
                    xf = false;
                }
                else
                {
                    a = 1f - (float)xLeft / _xTotal;
                    xt = (float)xfrac;
                }
            }

            for (int c = 0; c < ch; c++)
            {
                float y = Interp(rp, t, c);
                if (gain < 1f) y *= gain;
                if (xf) y = y * a + Interp(xp, xt, c) * (1f - a);
                dest[o + c] = y;
                _last[c] = y;
            }

            if (gain < 1f)
            {
                gain += _fadeStep;
                if (gain > 1f) gain = 1f;
            }

            frac += ratio;
            int adv = (int)frac;
            frac -= adv;
            rp += adv;

            if (xf)
            {
                xfrac += ratio;
                int xadv = (int)xfrac;
                xfrac -= xadv;
                xp += xadv;
                xLeft--;
            }
        }

        _frac = frac;
        _gain = gain;
        _xLeft = xLeft;
        _xPos = xp;
        _xFrac = xfrac;
        Volatile.Write(ref _readPos, rp);

        // --- нестача: згасання і нове накопичення запасу ---
        if (f < frames)
        {
            _primed = false;
            _tailGain = 1f;
            _underruns++;
            if (recentlyActive)
            {
                Interlocked.Increment(ref _starveEvents);
                Interlocked.Add(ref _starvedFrames, frames - f);
            }
            FillTail(dest, f, frames - f);
        }

        return dest.Length;
    }

    /// <summary>Кубічна (Catmull-Rom) інтерполяція між кадрами pos і pos+1. При t = 0 дає кадр pos без змін.</summary>
    private float Interp(long pos, float t, int c)
    {
        int ch = _ch;
        float x0 = _buf[(int)((pos - 1) & _mask) * ch + c];
        float x1 = _buf[(int)(pos & _mask) * ch + c];
        float x2 = _buf[(int)((pos + 1) & _mask) * ch + c];
        float x3 = _buf[(int)((pos + 2) & _mask) * ch + c];

        float c1 = 0.5f * (x2 - x0);
        float c2 = x0 - 2.5f * x1 + 2f * x2 - 0.5f * x3;
        float c3 = 0.5f * (x3 - x0) + 1.5f * (x1 - x2);
        return ((c3 * t + c2) * t + c1) * t + x1;
    }

    /// <summary>Згасання останнього звуку після нестачі, далі тиша.</summary>
    private void FillTail(Span<float> dest, int fromFrame, int count)
    {
        int ch = _ch;
        float g = _tailGain;
        int o = fromFrame * ch;

        for (int f = 0; f < count; f++, o += ch)
        {
            if (g > 1e-4f)
            {
                g *= _tailDecay;
                for (int c = 0; c < ch; c++) dest[o + c] = _last[c] * g;
            }
            else
            {
                g = 0f;
                for (int c = 0; c < ch; c++) dest[o + c] = 0f;
            }
        }
        _tailGain = g;
    }
}

/// <summary>Одне джерело в суматорі: гучність, mute, solo. Змінювати можна з будь-якого потоку.</summary>
public sealed class MixChannel
{
    internal MixChannel(ISampleProvider source, string name)
    {
        Source = source;
        Name = name;
    }

    public ISampleProvider Source { get; }
    public string Name { get; }

    public volatile float Volume = 1f;   // 0..1
    public volatile bool Muted;
    public volatile bool Solo;           // якщо solo є хоч у одного джерела, звучать лише вони

    internal volatile bool Removing;
    internal float Gain;                 // поточне згладжене підсилення (лише аудіопотік)
}

/// <summary>
/// Складає кілька джерел (однакового формату) в одне. Завжди повертає повний буфер.
/// Джерела додаються й прибираються на льоту: додане з'являється плавно (fade-in 10 мс),
/// прибране згасає (fade-out 10 мс) і лише потім виймається. Зміна volume/mute/solo теж плавна.
/// </summary>
public sealed class SumProvider : ISampleProvider
{
    private MixChannel[] _channels = Array.Empty<MixChannel>();
    private readonly object _lock = new();
    private float[] _tmp = Array.Empty<float>();
    private readonly float _step; // зміна підсилення за кадр (повний хід за 10 мс)

    public WaveFormat WaveFormat { get; }

    public SumProvider(WaveFormat format)
    {
        WaveFormat = format;
        _step = 1f / Math.Max(1, format.SampleRate / 100);
    }

    public MixChannel Add(ISampleProvider source, string name = "")
    {
        var ch = new MixChannel(source, name);
        lock (_lock)
        {
            _channels = _channels.Append(ch).ToArray();
        }
        return ch;
    }

    /// <summary>Починає плавне вимкнення джерела; з суматора його виймає аудіопотік, коли гучність дійде до нуля.</summary>
    public void Remove(MixChannel channel) => channel.Removing = true;

    public int Read(float[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public int Read(Span<float> buffer)
    {
        buffer.Clear();

        var snapshot = Volatile.Read(ref _channels);
        if (snapshot.Length == 0) return buffer.Length;

        if (_tmp.Length < buffer.Length) _tmp = new float[buffer.Length];
        var t = _tmp.AsSpan(0, buffer.Length);

        int ch = WaveFormat.Channels;
        bool anySolo = false;
        foreach (var c in snapshot)
            if (c.Solo && !c.Removing) { anySolo = true; break; }

        bool anyFinished = false;

        foreach (var c in snapshot)
        {
            // джерело читаємо завжди, навіть коли воно приглушене: його буфер має рухатись разом із виводом
            int n = c.Source.Read(t);
            int nf = Math.Min(n, buffer.Length) / ch;

            float target = c.Removing ? 0f
                : (c.Muted || (anySolo && !c.Solo)) ? 0f
                : c.Volume;
            float g = c.Gain;

            if (g == target)
            {
                if (target != 0f)
                {
                    int len = nf * ch;
                    if (target == 1f)
                        for (int i = 0; i < len; i++) buffer[i] += t[i];
                    else
                        for (int i = 0; i < len; i++) buffer[i] += t[i] * target;
                }
            }
            else
            {
                int i = 0;
                for (int f = 0; f < nf; f++)
                {
                    float d = target - g;
                    g += d > _step ? _step : d < -_step ? -_step : d;
                    for (int k = 0; k < ch; k++, i++)
                        buffer[i] += t[i] * g;
                }
                // якщо кадрів було менше, ніж у буфері, гучність усе одно доходить до цілі
                if (nf == 0) g = target;
            }

            c.Gain = g;
            if (c.Removing && g <= 0f) anyFinished = true;
        }

        if (anyFinished)
        {
            lock (_lock)
            {
                _channels = _channels.Where(c => !(c.Removing && c.Gain <= 0f)).ToArray();
            }
        }

        return buffer.Length;
    }
}
