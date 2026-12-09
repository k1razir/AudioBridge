using System;
using System.Threading;

namespace AudioBridge;

/// <summary>
/// Піковий лімітер із коротким випередженням (look-ahead) замість жорсткого Clamp.
/// Нижче стелі не чіпає звук (підсилення рівно 1). Піки вище стелі ловить плавним
/// зниженням підсилення, яке встигає опуститися ДО приходу піка, тому різких зрізів немає.
/// Канали зв'язані (одне підсилення на кадр), щоб не зміщувати стереобалансу.
/// Додає (lookMs - 1 кадр) затримки, ≈2 мс. Без виділення пам'яті під час роботи.
/// </summary>
internal sealed class PeakLimiter
{
    private readonly int _ch;
    private readonly int _look;        // довжина вікна, кадрів
    private readonly float _ceil;      // стеля, лінійна
    private readonly float _relCoef;   // швидкість відновлення підсилення

    private readonly float[] _delay;   // _look кадрів звуку
    private readonly float[] _req;     // кільце: підсилення з повільним відновленням
    private readonly float[] _min;     // кільце: мінімум по вікну
    private int _pos;
    private float _rel = 1f;
    private long _over, _limited;

    /// <summary>Кадри, де вхідний пік перевищував стелю (довелося б різати).</summary>
    public long OverFrames => Volatile.Read(ref _over);

    /// <summary>Кадри, де лімітер реально знижував гучність.</summary>
    public long LimitedFrames => Volatile.Read(ref _limited);

    public PeakLimiter(int sampleRate, int channels, float ceilingDb = -1f, float lookMs = 2f, float releaseMs = 80f)
    {
        _ch = channels;
        _look = Math.Max(2, (int)(sampleRate * lookMs / 1000f));
        _ceil = MathF.Pow(10f, ceilingDb / 20f);
        _relCoef = 1f - MathF.Exp(-1f / (releaseMs / 1000f * sampleRate));

        _delay = new float[_look * channels];
        _req = new float[_look];
        _min = new float[_look];
        Array.Fill(_req, 1f);
        Array.Fill(_min, 1f);
    }

    /// <summary>Обробляє буфер «на місці». Повертає піковий рівень після обробки.</summary>
    public float Process(Span<float> data)
    {
        int frames = data.Length / _ch;
        float outPeak = 0f;

        for (int f = 0; f < frames; f++)
        {
            int b = f * _ch;

            // пік поточного кадру серед усіх каналів
            float peak = 0f;
            for (int c = 0; c < _ch; c++)
            {
                float a = Math.Abs(data[b + c]);
                if (a > peak) peak = a;
            }

            if (peak > _ceil) _over++;

            // потрібне підсилення: миттєво вниз, повільно вгору
            float req = peak > _ceil ? _ceil / peak : 1f;
            _rel = Math.Min(req, _rel + (1f - _rel) * _relCoef);
            _req[_pos] = _rel;

            // мінімум по вікну, потім усереднення: підсилення опускається плавно й завчасно
            float mn = 1f;
            for (int k = 0; k < _look; k++)
                if (_req[k] < mn) mn = _req[k];
            _min[_pos] = mn;

            float sum = 0f;
            for (int k = 0; k < _look; k++) sum += _min[k];
            float g = sum / _look;
            if (g < 0.999f) _limited++;

            // вихід: звук із затримкою (_look - 1) кадрів
            int rd = _pos + 1;
            if (rd == _look) rd = 0;
            int rdBase = rd * _ch;
            int wrBase = _pos * _ch;

            for (int c = 0; c < _ch; c++)
            {
                float o = _delay[rdBase + c] * g;
                _delay[wrBase + c] = data[b + c];
                data[b + c] = o;

                float ao = Math.Abs(o);
                if (ao > outPeak) outPeak = ao;
            }

            _pos++;
            if (_pos == _look) _pos = 0;
        }

        return outPeak;
    }
}
