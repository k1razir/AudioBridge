using System;
using NAudio.Wave;

namespace AudioBridge;

/// <summary>Налаштування, які UI змінює «на льоту», а мікшер читає в аудіопотоці.</summary>
public sealed class MixSettings
{
    public volatile int Mode = 1;              // 0: лише мікрофон, 1: мікрофон + музика, 2: лише музика
    public volatile bool MicMuted = false;     // аварійне вимкнення мікрофона
    public volatile float MusicGain = 1.0f;    // гучність музики (0..1)
    public volatile float MicGain = 1.0f;      // гучність мікрофона (0..2)
    public volatile float DuckLevel = 0.3f;    // яка частка гучності музики лишається, коли ви говорите
    public volatile float Threshold = 0.0178f; // поріг гейта, ЛІНІЙНИЙ (UI задає його в дБ: -35 дБ ≈ 0.0178)
    public volatile int HoldMs = 300;          // скільки мс гейт лишається відкритим після останнього «голосу»
    public volatile int MinSoundMs = 25;       // скільки мс звук має триматися вище порога, щоб гейт відкрився
    public volatile int DenoiseMode = 0;       // 0: вимкнено, 1: RNNoise (шумозаглушення + VAD), 2: RNNoise лише як VAD (голос без змін)
    public volatile float DenoiseStrength = 1f; // 0..1, частка обробленого звуку (dry/wet) у режимі 1
    public volatile float VadThreshold = 0.5f; // мін. ймовірність голосу (VAD) для відкриття гейта; 0 = не враховувати

    // Фільтр на голосі. Можна міняти з UI «на льоту».
    // У режимі «лише музика» фільтр не працює завжди, незалежно від цих прапорців.
    public volatile bool VoiceFilterOff = false;        // true: фільтр повністю вимкнено (і HP, і LP)
    public volatile bool VoiceLowPassEnabled = false;   // LP за замовчуванням вимкнено
    public volatile float VoiceHighPassHz = 80f;        // зрізає гул, стукіт столу
    public volatile float VoiceLowPassHz = 12000f;      // діє, лише коли VoiceLowPassEnabled = true
}

/// <summary>
/// Смуговий фільтр голосу: HP + LP, кожен — 4-го порядку (два біквади Баттерворта).
/// HP і LP вмикаються окремо. Працює без виділення пам'яті, лише в аудіопотоці.
/// </summary>
internal sealed class VoiceBandpass
{
    private const int Stages = 2;
    private static readonly float[] ButterQ = { 0.5411961f, 1.3065630f }; // Q для 4-го порядку

    private readonly int _sr;
    private readonly int _ch;

    // коефіцієнти: по 5 на секцію (b0, b1, b2, a1, a2), нормовані на a0
    private readonly float[] _hp = new float[Stages * 5];
    private readonly float[] _lp = new float[Stages * 5];

    // стани (Direct Form II transposed), індекс = stage * ch + channel
    private readonly float[] _hz1, _hz2, _lz1, _lz2;

    private float _curHp = -1f, _curLp = -1f;
    private bool _hpWasOn, _lpWasOn;

    public VoiceBandpass(int sampleRate, int channels)
    {
        _sr = sampleRate;
        _ch = channels;
        _hz1 = new float[Stages * channels];
        _hz2 = new float[Stages * channels];
        _lz1 = new float[Stages * channels];
        _lz2 = new float[Stages * channels];
    }

    public void Update(float hpHz, float lpHz)
    {
        float nyq = _sr * 0.45f;
        hpHz = Math.Clamp(hpHz, 20f, nyq);
        lpHz = Math.Clamp(lpHz, 200f, nyq);

        if (hpHz != _curHp)
        {
            for (int s = 0; s < Stages; s++) Design(_hp, s * 5, hpHz, ButterQ[s], highPass: true);
            _curHp = hpHz;
        }
        if (lpHz != _curLp)
        {
            for (int s = 0; s < Stages; s++) Design(_lp, s * 5, lpHz, ButterQ[s], highPass: false);
            _curLp = lpHz;
        }
    }

    private void Design(float[] k, int o, float f, float q, bool highPass)
    {
        float w0 = 2f * MathF.PI * f / _sr;
        float cos = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / (2f * q);

        float b0, b1, b2;
        if (highPass)
        {
            b0 = (1f + cos) / 2f;
            b1 = -(1f + cos);
            b2 = (1f + cos) / 2f;
        }
        else
        {
            b0 = (1f - cos) / 2f;
            b1 = 1f - cos;
            b2 = (1f - cos) / 2f;
        }

        float a0 = 1f + alpha;
        k[o + 0] = b0 / a0;
        k[o + 1] = b1 / a0;
        k[o + 2] = b2 / a0;
        k[o + 3] = -2f * cos / a0;
        k[o + 4] = (1f - alpha) / a0;
    }

    private static float Step(float x, float[] k, int o, float[] z1, float[] z2, int i)
    {
        float y = k[o] * x + z1[i];
        z1[i] = k[o + 1] * x - k[o + 3] * y + z2[i];
        z2[i] = k[o + 2] * x - k[o + 4] * y;
        return y;
    }

    /// <summary>Фільтрує «на місці». Вимкнена секція пропускається; при повторному вмиканні її стан скидається.</summary>
    public void Process(Span<float> data, bool hpOn, bool lpOn)
    {
        if (hpOn && !_hpWasOn) { Array.Clear(_hz1); Array.Clear(_hz2); }
        if (lpOn && !_lpWasOn) { Array.Clear(_lz1); Array.Clear(_lz2); }
        _hpWasOn = hpOn;
        _lpWasOn = lpOn;

        if (!hpOn && !lpOn) return;

        int c = 0;
        for (int n = 0; n < data.Length; n++)
        {
            float x = data[n];
            if (hpOn)
                for (int s = 0; s < Stages; s++)
                    x = Step(x, _hp, s * 5, _hz1, _hz2, s * _ch + c);
            if (lpOn)
                for (int s = 0; s < Stages; s++)
                    x = Step(x, _lp, s * 5, _lz1, _lz2, s * _ch + c);
            data[n] = x;

            c++;
            if (c == _ch) c = 0;
        }
    }
}

public sealed class DuckingMixer : ISampleProvider, IDisposable
{
    private const float DetectHighPassHz = 150f;
    private const float EnvDecaySec = 0.010f;
    private const float ToleranceSec = 0.015f;
    private const float AttackMarginSec = 0.005f;
    private const float DelayLineSec = 0.25f;
    private const float VadHoldSec = 0.040f; // VAD «тримається» 40 мс, щоб короткі провали на приголосних не закривали гейт
    private const float LimiterCeilingDb = -1f; // стеля лімітера, дБFS

    private readonly ISampleProvider _music;
    private readonly ISampleProvider _mic;
    private readonly MixSettings _s;
    private float[] _micBuf = Array.Empty<float>();   // мікрофон зі стерео-FIFO
    private float[] _mono = Array.Empty<float>();     // мікрофон, зведений у моно (один раз)

    // Лінія затримки голосу: МОНО
    private readonly float[] _delay;
    private readonly int _delayCap;
    private int _w;

    // Фільтр детектора (моно)
    private float _hpX, _hpY;
    private readonly float _hpA;

    // Фільтр на голосі (моно)
    private readonly VoiceBandpass _voiceFilter;

    // Лімітер на виході (стерео)
    private readonly PeakLimiter _limiter;

    // Шумозаглушення RNNoise (моно; null, якщо недоступне)
    private RnnoiseDenoiser? _denoiser;
    private float[] _vadBuf = Array.Empty<float>();
    private bool _denoiseWasOn;
    private float _vadEnv = 1f;
    private readonly float _vadDecay;

    private float _env;
    private int _above;
    private int _below;
    private int _holdLeft;
    private float _gate;
    private float _duck = 1f;
    private readonly int _tolFrames, _marginFrames;
    private const float CloseRatio = 0.5f;        // гістерезис: відкритий гейт тримається, поки рівень > поріг * 0.5 (-6 дБ)
    private const float VadCloseRatio = 0.6f;     // і поки VAD > 60% від порога VAD
    private readonly float _envDecay, _gateAttack, _gateRelease, _duckAttack, _duckRelease;

    public volatile float MicPeak;
    public volatile float OutPeak;
    public volatile bool GateOpen;

    // Діагностика (лічильники з початку роботи)
    private long _micClipSamples;
    /// <summary>Кадри, де сирий мікрофон впирається в 0 дБFS (спотворення вже до програми; знизьте Input Volume у Windows).</summary>
    public long MicClipFrames => Volatile.Read(ref _micClipSamples) / Math.Max(1, WaveFormat.Channels);
    public long LimitedFrames => _limiter.LimitedFrames;
    public long LimiterOverFrames => _limiter.OverFrames;

    /// <summary>Не null, якщо RNNoise не вдалося запустити (мікшер тоді працює без нього).</summary>
    public string? DenoiseError { get; private set; }

    public WaveFormat WaveFormat { get; }

    public DuckingMixer(ISampleProvider music, ISampleProvider mic, MixSettings settings)
    {
        if (music.WaveFormat.SampleRate != mic.WaveFormat.SampleRate ||
            music.WaveFormat.Channels != mic.WaveFormat.Channels)
            throw new ArgumentException("Музика й мікрофон мають мати однакову частоту й кількість каналів.");

        _music = music;
        _mic = mic;
        _s = settings;
        WaveFormat = music.WaveFormat;
        int sr = WaveFormat.SampleRate;
        int ch = WaveFormat.Channels;
        float dt = 1f / sr;

        _tolFrames = (int)(sr * ToleranceSec);
        _marginFrames = (int)(sr * AttackMarginSec);
        _envDecay = MathF.Exp(-1f / (EnvDecaySec * sr));
        _gateAttack = Coef(0.005f, sr);
        _gateRelease = Coef(0.050f, sr);
        _duckAttack = Coef(0.030f, sr);
        _duckRelease = Coef(0.400f, sr);

        _delayCap = (int)(sr * DelayLineSec);
        _delay = new float[_delayCap]; // моно

        // Фільтр детектора
        float rcDet = 1f / (2f * MathF.PI * DetectHighPassHz);
        _hpA = rcDet / (rcDet + dt);

        // Фільтр на голосі: мікрофон моно, тому 1 канал
        _voiceFilter = new VoiceBandpass(sr, 1);
        _voiceFilter.Update(_s.VoiceHighPassHz, _s.VoiceLowPassHz);

        // Лімітер на виході
        _limiter = new PeakLimiter(sr, ch, LimiterCeilingDb);

        // Шумозаглушення RNNoise (потребує 48 кГц і rnnoise.dll); один канал, бо мікрофон моно
        _vadDecay = MathF.Exp(-1f / (VadHoldSec * sr));
        if (sr != RnnoiseDenoiser.SampleRate)
        {
            DenoiseError = "потрібна частота 48 кГц";
        }
        else
        {
            try { _denoiser = new RnnoiseDenoiser(1); }
            catch (Exception ex) { DenoiseError = ex.Message; }
        }
    }

    private static float Coef(float seconds, int sampleRate)
        => 1f - MathF.Exp(-1f / (seconds * sampleRate));

    public int Read(float[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public int Read(Span<float> buffer)
    {
        int count = buffer.Length;
        int ch = WaveFormat.Channels;
        int sr = WaveFormat.SampleRate;
        int frames = count / ch;

        // 1) музика
        int got = _music.Read(buffer);
        if (got < count) buffer.Slice(got).Clear();

        // 2) мікрофон зі стерео-FIFO → МОНО (один раз; далі весь ланцюг голосу моно)
        if (_micBuf.Length < count) _micBuf = new float[count];
        var micSpan = _micBuf.AsSpan(0, count);
        int micGot = _mic.Read(micSpan);
        if (micGot < count) micSpan.Slice(micGot).Clear();

        long clips = 0;
        for (int i = 0; i < count; i++)
            if (Math.Abs(micSpan[i]) >= 0.999f) clips++;
        if (clips > 0) _micClipSamples += clips;

        if (_mono.Length < frames)
        {
            _mono = new float[frames];
            _vadBuf = new float[frames];
        }
        var mono = _mono.AsSpan(0, frames);
        if (ch == 1)
        {
            micSpan.Slice(0, frames).CopyTo(mono);
        }
        else
        {
            float inv = 1f / ch;
            for (int f = 0, i = 0; f < frames; f++)
            {
                float sum = 0f;
                for (int c = 0; c < ch; c++) sum += _micBuf[i++];
                mono[f] = sum * inv;
            }
        }

        int mode = _s.Mode;
        bool voiceMode = mode != 2;
        bool musicOn = mode != 0;
        bool muted = _s.MicMuted;

        // --- ШУМОЗАГЛУШЕННЯ RNNoise (+10 мс) і VAD: на сирому сигналі, до фільтра.
        //     У режимі «лише музика» голос не передається, тому не витрачаємо на нього CPU.
        //     Режим 1: оброблений звук змішується з оригіналом за DenoiseStrength (dry/wet, оригінал
        //     вирівняний за часом). Режим 2: голос лишається оригінальним, RNNoise лише дає VAD для гейта.
        int dnMode = _s.DenoiseMode;
        var denoiser = _denoiser;
        bool denoiseOn = denoiser != null && dnMode != 0 && voiceMode;
        if (denoiseOn)
        {
            if (!_denoiseWasOn) denoiser!.Reset(); // після обходу не віддаємо старі кадри
            float wet = dnMode == 2 ? 0f : _s.DenoiseStrength;
            denoiser!.Process(mono, _vadBuf.AsSpan(0, frames), wet);
        }
        _denoiseWasOn = denoiseOn;

        // --- ФІЛЬТР ГОЛОСУ: HP 24 дБ/окт, LP за бажанням. У режимі «лише музика» вимкнено завжди ---
        bool filterOn = voiceMode && !_s.VoiceFilterOff;
        _voiceFilter.Update(_s.VoiceHighPassHz, _s.VoiceLowPassHz);
        _voiceFilter.Process(mono, filterOn, filterOn && _s.VoiceLowPassEnabled);
        // ------------------------------------------------------

        float musicGain = _s.MusicGain;
        float micGain = _s.MicGain;
        float duckLevel = _s.DuckLevel;
        float threshold = _s.Threshold;
        float vadThr = _s.VadThreshold;
        float closeThreshold = threshold * CloseRatio;
        int holdFrames = (int)((long)sr * Math.Clamp(_s.HoldMs, 50, 2000) / 1000);
        bool useVad = denoiseOn && vadThr > 0f;

        int minMs = _s.MinSoundMs;
        int minFrames = Math.Max(1, (int)((long)sr * minMs / 1000));
        int delayFrames = minMs > 0 ? minFrames + _marginFrames : 0;
        if (delayFrames > _delayCap - 1) delayFrames = _delayCap - 1;
        if (minFrames > delayFrames) minFrames = Math.Max(1, delayFrames);

        float micPeak = 0f;
        bool lastActive = false;

        for (int f = 0; f < frames; f++)
        {
            float x = mono[f]; // вже зашумозаглушений і відфільтрований

            // --- детектор ---
            float y = _hpA * (_hpY + x - _hpX);
            _hpX = x;
            _hpY = y;
            float level = Math.Abs(y);
            _env = Math.Max(level, _env * _envDecay);
            if (_env > micPeak) micPeak = _env;

            // VAD від RNNoise (вирівняний за часом зі звуком): без голосу гейт не відкривається
            float vad = denoiseOn ? _vadBuf[f] : 1f;
            _vadEnv = Math.Max(vad, _vadEnv * _vadDecay);
            bool loud = _env > threshold && (!useVad || _vadEnv >= vadThr);

            if (loud)
            {
                _above++;
                _below = 0;
            }
            else
            {
                _below++;
                if (_below > _tolFrames) _above = 0;
            }

            // відкрити: звук достатньо довгий над порогом; утримувати: нижчий поріг (гістерезис),
            // щоб гейт не різав голос між складами й наприкінці слів
            bool sustain = _env > closeThreshold && (!useVad || _vadEnv >= vadThr * VadCloseRatio);
            if ((loud && _above >= minFrames) || (_holdLeft > 0 && sustain))
                _holdLeft = holdFrames;

            bool open = _holdLeft > 0;
            if (_holdLeft > 0) _holdLeft--;

            bool voiceActive = voiceMode && !muted && open;
            lastActive = voiceActive;

            float gateTarget = voiceActive ? 1f : 0f;
            _gate += (gateTarget - _gate) * (gateTarget > _gate ? _gateAttack : _gateRelease);

            float duckTarget = (voiceActive && musicOn) ? duckLevel : 1f;
            _duck += (duckTarget - _duck) * (duckTarget < _duck ? _duckAttack : _duckRelease);

            // --- лінія затримки (моно) ---
            _delay[_w] = x;
            int r = _w - delayFrames;
            if (r < 0) r += _delayCap;
            _w++;
            if (_w >= _delayCap) _w = 0;

            // --- мікс: один голосовий семпл розкладається на обидва канали ---
            float v = voiceMode ? _delay[r] * micGain * _gate : 0f;
            float musicScale = musicOn ? musicGain * _duck : 0f;
            int b = f * ch;
            for (int c = 0; c < ch; c++)
                buffer[b + c] = buffer[b + c] * musicScale + v;
        }

        // --- лімітер замість Clamp: нижче стелі не чіпає звук ---
        float outPeak = _limiter.Process(buffer.Slice(0, frames * ch));

        MicPeak = Math.Max(MicPeak, micPeak);
        OutPeak = Math.Max(OutPeak, outPeak);
        GateOpen = lastActive;
        return count;
    }

    public void Dispose()
    {
        var d = _denoiser;
        _denoiser = null;
        d?.Dispose();
    }
}
