using XPhone.Adb;
using XPhone.Settings;

namespace XPhone.Scrcpy;

public enum LagCause
{
    /// <summary>Сеть между телефоном и компьютером не успевает.</summary>
    Network,
    /// <summary>Кадры доходят, но компьютер не успевает их показать.</summary>
    Pc,
    /// <summary>Телефон перегрелся и сбавил скорость.</summary>
    PhoneHot,
    /// <summary>Кадры теряются, но проверить сеть не удалось.</summary>
    Unclear,
}

/// <summary>Подсказка: что случилось, что сделать и (если есть) настройка, которую можно поменять кнопкой.</summary>
public sealed record LagAdvice(LagCause Cause, string Title, string Hint, string ActionText, Action<PhoneProfile>? Apply);

/// <summary>
/// Ищет вероятную причину рывков. Низкий FPS сам по себе — не рывки: телефон шлёт кадры, только когда
/// картинка меняется, поэтому в меню их мало. Судим по прямым признакам: компьютер пропустил кадры,
/// ответ телефона по сети задерживается или теряется, телефон сообщает о перегреве.
/// Все методы вызываются из одного потока. Время — в миллисекундах (Environment.TickCount64).
/// </summary>
public sealed class StreamHealth
{
    private const int WindowMs = 15_000, WarmupMs = 6_000, PeakMs = 60_000;
    private const int SlowPingMs = 80;

    private readonly bool _network;
    private readonly long _startedAt;
    private readonly List<(long At, int Fps, int Skipped)> _seconds = new();
    private readonly List<(long At, int? Ms)> _pings = new();
    private bool _pingWorks;
    private int _heat;
    private long _heatAt = long.MinValue / 2, _heatAskedAt = long.MinValue / 2;

    public StreamHealth(bool network, long now)
    {
        _network = network;
        _startedAt = now;
    }

    /// <summary>Худший ответ телефона за последние секунды (мс).</summary>
    public int WorstPingMs => _pings.Max(p => p.Ms) ?? 0;

    /// <summary>Раз в секунду от scrcpy: сколько кадров показано и сколько пропущено.</summary>
    public void AddSecond(long now, int fps, int skipped)
    {
        if (now - _startedAt < WarmupMs) return; // при запуске рывки неизбежны
        _seconds.Add((now, fps, skipped));
        _seconds.RemoveAll(s => now - s.At > PeakMs);
    }

    /// <summary>Ответ телефона по сети; null — не ответил.</summary>
    public void AddPing(long now, int? ms)
    {
        if (ms != null) _pingWorks = true;
        if (now - _startedAt < WarmupMs) return;
        // На неподвижной картинке данных почти нет, Wi-Fi телефона «дремлет» и отвечает медленно — это не рывки.
        if (ms != null && (_seconds.Count == 0 || _seconds[^1].Fps < 20)) ms = Math.Min(ms.Value, SlowPingMs - 1);
        _pings.Add((now, ms));
        _pings.RemoveAll(p => now - p.At > WindowMs);
    }

    /// <summary>Состояние нагрева из dumpsys thermalservice: 0 — норма, 2 и выше — телефон сбавляет скорость.</summary>
    public void SetHeat(long now, int status) { _heat = status; _heatAt = now; }

    /// <summary>FPS заметно просел — стоит один раз спросить телефон о нагреве (не чаще раза в минуту).</summary>
    public bool ShouldAskHeat(long now)
    {
        if (now - _heatAskedAt < 60_000 || Dips(now) < 5) return false;
        _heatAskedAt = now;
        return true;
    }

    private int Dips(long now)
    {
        if (_seconds.Count == 0) return 0;
        int peak = _seconds.Max(s => s.Fps);
        return peak < 25 ? 0 : _seconds.Count(s => now - s.At <= WindowMs && s.Fps < peak * 0.65);
    }

    public LagCause? Find(long now)
    {
        int skips = _seconds.Count(s => now - s.At <= WindowMs && s.Skipped >= Math.Max(3, (s.Fps + s.Skipped) / 10));
        int dips = Dips(now);
        if (_network && _pingWorks)
        {
            int lost = _pings.Count(p => now - p.At <= WindowMs && p.Ms == null);
            int bad = lost + _pings.Count(p => now - p.At <= WindowMs && p.Ms >= SlowPingMs);
            if (bad >= 3 && (skips > 0 || dips >= 2)) return LagCause.Network;
        }
        if (dips >= 5 && _heat >= 2 && now - _heatAt < 90_000) return LagCause.PhoneHot;
        if (skips >= 3) return _network && !_pingWorks ? LagCause.Unclear : LagCause.Pc;
        return null;
    }

    public static LagAdvice Advise(LagCause cause, PhoneDevice d, PhoneProfile p, int worstPingMs)
    {
        int lines = ScrcpyArgs.EffectiveLines(d, p), mbps = ScrcpyArgs.BitrateMbps(d, p), auto = ScrcpyArgs.AutoBitrateMbps(d, p);
        (string Text, Action<PhoneProfile>? Run) none = ("", null);
        (string Text, Action<PhoneProfile>? Run) fps60 = ("Поставить 60 FPS", x => x.Fps = 60);
        (string Text, Action<PhoneProfile>? Run) p720 = ("Поставить 720p", x => x.Quality = QualityMode.P720);

        if (cause is LagCause.Network or LagCause.Unclear)
        {
            int lower = Math.Max(4, mbps * 2 / 3);
            var act = mbps > auto ? ($"Битрейт «Авто» (≈{auto} Мбит/с)", x => x.BitrateMbps = 0)
                : p.LowLatency ? ("Выключить «Минимальную задержку»", x => x.LowLatency = false)
                : mbps > 6 ? ($"Снизить битрейт до {lower} Мбит/с", x => x.BitrateMbps = lower)
                : lines > 720 ? p720 : none;
            if (cause == LagCause.Unclear)
                return new(cause, "Часть кадров теряется",
                    "Скорее всего, мешает связь с телефоном. Подключите телефон кабелем: если рывки пропадут, дело в сети. " +
                    "Если останутся — не успевает компьютер, тогда снизьте FPS или качество.", act.Item1, act.Item2);
            string net = d.Transport == Transport.Wifi ? "Wi-Fi" : "Сеть";
            string seen = worstPingMs >= SlowPingMs ? $"Ответ телефона задерживался до {worstPingMs} мс. " : "Часть ответов телефона терялась. ";
            return new(cause, $"Рывки: {net} не успевает",
                seen + "В быстрых сценах видео весит больше, и связь не справляется. " +
                "Надёжнее всего — кабель USB. По Wi-Fi помогут сеть 5 ГГц и место ближе к роутеру.", act.Item1, act.Item2);
        }
        if (cause == LagCause.PhoneHot)
        {
            var act = p.Fps > 60 ? fps60 : lines > 720 ? p720 : none;
            return new(cause, "Рывки: телефон нагрелся",
                "Телефон сообщает о перегреве и сбавляет скорость. Дайте ему остыть: снимите чехол, убавьте яркость, " +
                "не заряжайте быстрой зарядкой во время игры.", act.Item1, act.Item2);
        }
        {
            var act = p.Fps > 60 ? fps60
                : p.Codec == VideoCodec.H265 ? ("Переключить на H.264", x => x.Codec = VideoCodec.H264)
                : lines > 720 ? p720 : none;
            return new(cause, "Рывки: компьютер не успевает",
                "Кадры с телефона приходят, но часть из них компьютер не успевает показать. " +
                "Закройте тяжёлые программы, а если идёт запись в OBS — снизьте нагрузку там.", act.Item1, act.Item2);
        }
    }
}
