using System;
using System.Runtime.InteropServices;

namespace AudioBridge;

/// <summary>Прямі виклики rnnoise.dll (її копіює в папку програми NuGet-пакет YellowDogMan.RRNoise.NET).</summary>
internal static unsafe class RnnoiseNative
{
    private const string Lib = "rnnoise";

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr rnnoise_create(IntPtr model);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void rnnoise_destroy(IntPtr state);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern float rnnoise_process_frame(IntPtr state, float* output, float* input);
}

/// <summary>
/// Потокове шумозаглушення RNNoise для чергованих (interleaved) семплів, 48 кГц.
/// RNNoise працює кадрами по 480 семплів (10 мс), тому додає рівно 10 мс затримки.
/// Кожен канал має власний стан мережі. Без виділення пам'яті під час роботи.
/// Для кожного кадру (frame = по одному семплу на канал) повертає ймовірність голосу (VAD, 0..1),
/// вирівняну за часом із вихідним звуком.
/// </summary>
public sealed unsafe class RnnoiseDenoiser : IDisposable
{
    public const int FrameSize = 480;
    public const int SampleRate = 48000;

    private const float Scale = 32768f;
    private const float Inv = 1f / 32768f;

    private readonly int _ch;
    private IntPtr[] _state;
    private readonly float[][] _in;
    private readonly float[][] _out;
    private int _pos;
    private float _vad;   // VAD кадру, що зараз «віддається» на вихід
    private float _wet = -1f; // поточна (згладжена) частка обробленого звуку; -1 = ще не задано
    private const float WetCoef = 0.001f; // ~20 мс згладжування зміни сили, без клацань
    private bool _disposed;

    public RnnoiseDenoiser(int channels)
    {
        _ch = channels;
        _state = new IntPtr[channels];
        _in = new float[channels][];
        _out = new float[channels][];

        for (int c = 0; c < channels; c++)
        {
            _in[c] = new float[FrameSize];
            _out[c] = new float[FrameSize];
            _state[c] = RnnoiseNative.rnnoise_create(IntPtr.Zero);
            if (_state[c] == IntPtr.Zero)
            {
                Dispose();
                throw new InvalidOperationException("rnnoise_create повернув null.");
            }
        }
    }

    /// <summary>
    /// Обробляє буфер «на місці». vadPerFrame має бути довжиною не менше data.Length / channels.
    /// wet: частка обробленого звуку на виході (1 = лише RNNoise, 0 = лише оригінал). Оригінал
    /// затримується рівно на кадр (10 мс), як і оброблений звук, тому змішування без гребінчастого
    /// фільтра. При wet = 0 звук не змінюється (лише +10 мс), а VAD усе одно рахується.
    /// </summary>
    public void Process(Span<float> data, Span<float> vadPerFrame, float wet = 1f)
    {
        if (_disposed) return;

        wet = Math.Clamp(wet, 0f, 1f);
        if (_wet < 0f) _wet = wet;

        int frames = data.Length / _ch;
        int idx = 0;

        for (int f = 0; f < frames; f++)
        {
            _wet += (wet - _wet) * WetCoef;
            float w = _wet;

            for (int c = 0; c < _ch; c++)
            {
                float x = data[idx];
                float dry = _in[c][_pos] * Inv;  // вхід на кадр раніше: збігається за часом із виходом RNNoise
                float wetOut = _out[c][_pos];    // уже оброблений звук попереднього кадру
                data[idx] = dry + (wetOut - dry) * w;
                _in[c][_pos] = x * Scale;
                idx++;
            }

            vadPerFrame[f] = _vad;

            if (++_pos == FrameSize)
            {
                _pos = 0;
                RunFrame();
            }
        }
    }

    /// <summary>Скидає накопичені кадри (коли шумозаглушення вмикають після обходу), щоб не пролунав старий звук.</summary>
    public void Reset()
    {
        if (_disposed) return;
        _pos = 0;
        _vad = 0f;
        _wet = -1f;
        for (int c = 0; c < _ch; c++)
        {
            Array.Clear(_in[c]);
            Array.Clear(_out[c]);
        }
    }

    private void RunFrame()
    {
        float vad = 0f;
        for (int c = 0; c < _ch; c++)
        {
            float p;
            fixed (float* pi = _in[c])
            fixed (float* po = _out[c])
                p = RnnoiseNative.rnnoise_process_frame(_state[c], po, pi);

            if (p > vad) vad = p;

            var o = _out[c];
            for (int i = 0; i < FrameSize; i++) o[i] *= Inv;
        }
        _vad = vad;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        for (int c = 0; c < _state.Length; c++)
        {
            if (_state[c] != IntPtr.Zero)
            {
                RnnoiseNative.rnnoise_destroy(_state[c]);
                _state[c] = IntPtr.Zero;
            }
        }
        GC.SuppressFinalize(this);
    }

    ~RnnoiseDenoiser() => Dispose();
}
