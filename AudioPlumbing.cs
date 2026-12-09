using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NAudio.Wave;

namespace AudioBridge;

/// <summary>
/// Простий потокобезпечний буфер для float-семплів (запис з одного потоку, читання з іншого).
/// Не виділяє пам'ять під час роботи. Якщо накопичилося більше за maxLatencyMs,
/// найстаріші дані відкидаються, тому затримка не може «наповзати» через дрейф годинників.
/// Prefill: читання починається, лише коли накопичено prefillMs; після повного спорожнення
/// (нестача даних) буфер знову накопичує запас, щоб не «рвати» звук дрібними обривками.
/// </summary>
public sealed class SampleFifo : ISampleProvider
{
    private readonly float[] _buf;
    private readonly int _maxSamples;
    private readonly int _channels;
    private readonly object _lock = new();
    private readonly int _prefillSamples;
    private int _read;
    private int _count;
    private bool _primed;
    private int _underruns;
    private long _dropped;
    private long _dropEvents;      // скільки разів переповнення змусило відкинути дані
    private long _starveEvents;    // скільки разів читач не отримав повний буфер (джерело було «живе»)
    private long _starvedSamples;  // скільки семплів не вистачило
    private long _lastWriteTicks;  // коли востаннє надходили дані (мс, Environment.TickCount64)
    private const long ActiveWindowMs = 250; // джерело вважається «живим», якщо дані були не пізніше цього

    public WaveFormat WaveFormat { get; }

    /// <summary>Скільки разів буфер спорожнів під час відтворення (після prefill).</summary>
    public int Underruns { get { lock (_lock) return _underruns; } }

    /// <summary>Скільки семплів відкинуто через переповнення (дрейф годинників, ліміт затримки).</summary>
    public long DroppedSamples => Volatile.Read(ref _dropped);

    /// <summary>Скільки переповнень (кожне = відкинуті дані = клацання).</summary>
    public long DropEvents => Volatile.Read(ref _dropEvents);

    /// <summary>Скільки разів даних не вистачило, поки джерело було активним (кожне = клацання/провал).
    /// Тиша (програма нічого не грає, дані не надходять) сюди не рахується.</summary>
    public long StarveEvents => Volatile.Read(ref _starveEvents);

    public long DroppedMs => DroppedSamples * 1000 / (WaveFormat.SampleRate * _channels);
    public long StarvedMs => Volatile.Read(ref _starvedSamples) * 1000 / (WaveFormat.SampleRate * _channels);

    public SampleFifo(WaveFormat format, int maxLatencyMs, int prefillMs = 0)
    {
        WaveFormat = format;
        _channels = format.Channels;

        int perMs = format.SampleRate * _channels / 1000;
        int max = Math.Max(_channels * 64, perMs * maxLatencyMs);
        max -= max % _channels;

        _maxSamples = max;
        _buf = new float[max * 4]; // фізичний запас більший за ліміт затримки

        // запас до старту читання: не більше половини ліміту затримки
        int pre = Math.Min(perMs * Math.Max(0, prefillMs), max / 2);
        pre -= pre % _channels;
        _prefillSamples = pre;
        _primed = pre == 0;
    }

    public void Write(ReadOnlySpan<float> data)
    {
        lock (_lock)
        {
            long droppedBefore = _dropped;
            _lastWriteTicks = Environment.TickCount64;

            if (data.Length > _buf.Length)
                data = data.Slice(data.Length - _buf.Length); // лишаємо найновіше

            int free = _buf.Length - _count;
            if (data.Length > free)
                Drop(data.Length - free);

            int w = (_read + _count) % _buf.Length;
            int first = Math.Min(data.Length, _buf.Length - w);
            data.Slice(0, first).CopyTo(_buf.AsSpan(w, first));
            data.Slice(first).CopyTo(_buf.AsSpan(0, data.Length - first));
            _count += data.Length;

            // обмеження затримки
            int excess = _count - _maxSamples;
            if (excess > 0)
            {
                excess -= excess % _channels;
                if (excess > 0) Drop(excess);
            }

            if (_dropped != droppedBefore) _dropEvents++;
        }
    }

    private void Drop(int n)
    {
        _read = (_read + n) % _buf.Length;
        _count -= n;
        _dropped += n;
    }

    public int Read(float[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public int Read(Span<float> destination)
    {
        lock (_lock)
        {
            // чекаємо, поки назбирається цільовий запас
            if (!_primed)
            {
                if (_count < _prefillSamples) return 0;
                _primed = true;
            }

            int n = Math.Min(destination.Length, _count);
            n -= n % _channels;

            int first = Math.Min(n, _buf.Length - _read);
            _buf.AsSpan(_read, first).CopyTo(destination);
            _buf.AsSpan(0, n - first).CopyTo(destination.Slice(first));

            _read = (_read + n) % _buf.Length;
            _count -= n;

            // нестача: не вистачило даних, хоча джерело щойно присилало їх (не просто тиша)
            if (n < destination.Length && Environment.TickCount64 - _lastWriteTicks < ActiveWindowMs)
            {
                _starveEvents++;
                _starvedSamples += destination.Length - n;
            }

            // дані скінчилися раніше, ніж плеєр попросив: нестача, потрібен новий prefill
            if (n < destination.Length && _count < _channels && _prefillSamples > 0)
            {
                _primed = false;
                _underruns++;
            }
            return n;
        }
    }
}

/// <summary>
/// Складає кілька джерел (однакового формату) в одне. Завжди повертає повний буфер.
/// Джерела можна додавати й прибирати під час роботи (з будь-якого потоку).
/// </summary>
public sealed class SumProvider : ISampleProvider
{
    private ISampleProvider[] _sources;
    private readonly object _lock = new();
    private float[] _tmp = Array.Empty<float>();

    public WaveFormat WaveFormat { get; }

    public SumProvider(WaveFormat format, IEnumerable<ISampleProvider> sources)
    {
        WaveFormat = format;
        _sources = sources.ToArray();
    }

    public void Add(ISampleProvider source)
    {
        lock (_lock)
        {
            _sources = _sources.Append(source).ToArray();
        }
    }

    public void Remove(ISampleProvider source)
    {
        lock (_lock)
        {
            _sources = _sources.Where(s => !ReferenceEquals(s, source)).ToArray();
        }
    }

    public int Read(float[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public int Read(Span<float> buffer)
    {
        buffer.Clear();

        var snapshot = Volatile.Read(ref _sources);
        if (snapshot.Length == 0) return buffer.Length;

        if (_tmp.Length < buffer.Length) _tmp = new float[buffer.Length];
        var t = _tmp.AsSpan(0, buffer.Length);

        foreach (var s in snapshot)
        {
            int n = s.Read(t);
            for (int i = 0; i < n; i++)
                buffer[i] += t[i];
        }
        return buffer.Length;
    }
}
