using Microsoft.UI.Dispatching;

namespace WinDouYin.Service;

/// <summary>
/// Xbox 手柄（XInput）输入源：后台线程轮询四路手柄，按当前那张映射表把按键/摇杆翻成动作名，
/// 经 UI 线程投给 <see cref="Pressed"/>。动作名就是 <see cref="GamepadActions"/> 里的 Tag，
/// 与键盘、系统热键同一批（另有 prev/next/seek-back/seek-fwd/vol-up/vol-down 这几枚本仓专用），
/// 由 <c>MainWindow</c> 路由到与键盘完全相同的入口——动作实现一处不写第二份。
/// <para>
/// 映射表由设置页「控制器」那一页改（落 settings.json 的 <c>GamepadButtons</c>），
/// 这里只照着跑：<see cref="Apply"/> 整盘换表，没换过就照 <see cref="GamepadActions"/> 的默认表。
/// </para>
/// <para>
/// 只认 XInput 兼容设备（Xbox 官方手柄、第三方手柄的 XInput 模式）。Switch Pro / DualShock
/// 这类原始 HID 设备要另走 RawGameController，本类不猜。
/// </para>
/// <para>
/// **只有本程序是前台时才读**（<see cref="ForegroundGate"/>：当前前台窗口属于本进程，主窗/小窗/聊天窗都算）：
/// 用户在别的程序里打游戏时，手柄不该还在拨我们的视频。失焦期间按下的键不算数，回来也补不上；
/// 正在震的那一发也会当场掐掉，不会带进别的程序里继续响。
/// </para>
/// <para>
/// Skia/Uno 档没有 XInput 这一套，整段退成空桩（与 <see cref="GlobalHotkeys"/> 同一写法）。
/// </para>
/// </summary>
public static class GamepadInput
{
#if HAS_UNO

    /// <summary>某个动作被拨出（Skia 档恒不触发，仅为公共面与 Windows 档对齐）。</summary>
    public static event Action<string, double>? Pressed
    {
        add { }
        remove { }
    }

    /// <summary>某一枚手柄键刚被按下（设置页捕获改键用；Skia 档恒不触发）。</summary>
    public static event Action<GamepadButton>? ButtonPressed
    {
        add { }
        remove { }
    }

    public static void Attach(Microsoft.UI.Dispatching.DispatcherQueue queue)
    {
    }

    public static void Apply(IReadOnlyList<(string Tag, GamepadButton Button)> bindings)
    {
    }

    /// <summary>震动反馈总开关（Skia 档恒为死开关）。</summary>
    public static bool HapticsEnabled { get; set; }

    public static void PlayHaptic(string action)
    {
    }

    public static void PlaySeekHaptic(int direction)
    {
    }

    public static void PlayScrollHaptic()
    {
    }

    public static void PlayScrollEdgeHaptic()
    {
    }

    public static void Detach()
    {
    }

#else

    private const int ButtonCount = (int)GamepadButton.RSRight + 1;

    // XInput 的按钮位（XINPUT_GAMEPAD_*）
    private const ushort XInputDPadUp = 0x0001;
    private const ushort XInputDPadDown = 0x0002;
    private const ushort XInputDPadLeft = 0x0004;
    private const ushort XInputDPadRight = 0x0008;
    private const ushort XInputStart = 0x0010;
    private const ushort XInputBack = 0x0020;
    private const ushort XInputLeftShoulder = 0x0100;
    private const ushort XInputRightShoulder = 0x0200;
    private const ushort XInputA = 0x1000;
    private const ushort XInputB = 0x2000;
    private const ushort XInputX = 0x4000;
    private const ushort XInputY = 0x8000;

    /// <summary>摇杆死区：超过满量程的这个比例才算这个方向（45% 够稳，又不用推到底）。</summary>
    private const float StickDeadzone = 0.45f;

    /// <summary>扳机压过一半才算按下（模拟量不该拿"一点点"当开关）。</summary>
    private const byte TriggerThreshold = 128;

    /// <summary>按住之后隔多久开始连发、之后每隔多久一发（只对翻条/进度/音量那几枚生效）。</summary>
    private const int RepeatDelayMs = 380;
    private const int RepeatIntervalMs = 90;

    /// <summary>前台时多久读一次手柄（16ms ≈ 60Hz，按键延迟看不出来）；后台放长，省得过一秒唤醒六十次。</summary>
    private const int ActivePollMs = 16;
    private const int IdlePollMs = 120;

    private static readonly short StickThreshold = (short)(short.MaxValue * StickDeadzone);

    /// <summary>这一枚键现在绑的是哪个动作（null = 没绑：捕获态照样收，动作不发）。换表时整个换掉。</summary>
    private static volatile string?[] _tags = DefaultTags();

    /// <summary>与 <see cref="_tags"/> 同下标：这一枚按住要不要连发。</summary>
    private static volatile bool[] _repeat = DefaultRepeats();

    /// <summary>每枚键这一轮被按住多久了（-1 = 没按）：连发节拍按动作各记各的。</summary>
    private static readonly long[] HeldSince = Filled(-1);

    private static readonly long[] LastEmit = new long[ButtonCount];

    private static Thread? _thread;
    private static volatile bool _running;
    private static DispatcherQueue? _queue;
    private static bool _connected;

    // ==== 震动反馈 ====

    /// <summary>马达满量程（XINPUT_VIBRATION 是 0..65535）。</summary>
    private const double HapticPeak = 65535;

    /// <summary>这一发震动最短间隔：连发（按住翻条每 90ms 一发）不该响成一片。</summary>
    private const int HapticDebounceMs = 150;

    /// <summary>快进/快退那一档：一发多长、连发之间留多久（比 <see cref="HapticDebounceMs"/> 短，按住才连续）。</summary>
    private const int HapticSeekMs = 80;
    private const int HapticSeekDebounceMs = 60;

    /// <summary>
    /// 快进/快退的震动：**往哪边拨就只有那边那只马达响**（前进＝右、回退＝左），
    /// 一次连续拨动里越拨越大（第一发 Base，之后每发 +Step，封顶 Max）；
    /// 停手 <see cref="SeekRampResetMs"/> 以上或换方向就从头起。
    /// </summary>
    private const double SeekHapticBase = 0.18;
    private const double SeekHapticStep = 0.10;
    private const double SeekHapticMax = 0.85;
    private const int SeekRampResetMs = 600;

    /// <summary>右马达是高频轻震、同数值下体感更弱，前进那一路乘这个补偿。</summary>
    private const double SeekHapticRightGain = 1.25;

    /// <summary>滚评论：每滚一步一发很轻的对称 tick；滚到顶/底给一发"顶住"回执（带独立节流）。</summary>
    private const int ScrollHapticMs = 30;
    private const int ScrollHapticDebounceMs = 50;
    private const int ScrollEdgeDebounceMs = 300;

    /// <summary>四个槽位这帧读没读到设备：震动要发给真正连着的那几路。</summary>
    private static readonly bool[] SlotConnected = new bool[4];

    private static ushort _hapticLeft;
    private static ushort _hapticRight;
    private static long _hapticStartTick;
    private static long _hapticUntilTick;
    private static long _lastHapticTick;
    private static long _lastSeekHapticTick;
    private static long _seekRampTick;
    private static double _seekRamp;
    private static int _seekDirection;
    private static long _lastScrollHapticTick;
    private static long _lastScrollEdgeTick;
    private static bool _hapticRunning;
    private static bool _foregroundActive;


    /// <summary>
    /// xinput1_4.dll 只在第一次真要读的时候试装：老系统/被剥离的镜像里没有这枚时，
    /// 手柄整块安静地不可用，而不是让启动就抛 DllNotFoundException。
    /// </summary>
    private static bool _loadFailed;

    /// <summary>
    /// 某个动作被拨出：UI 线程上抛，动作名见 <see cref="GamepadActions"/>。连发会重复来。
    /// 第二个参数是**模拟量强度**（0..1）：摇杆推出来的方向给推杆比例，数字按键/十字键给 0——
    /// 快进/快退靠它把速度做成可变的（见 MainWindow 的 seek 分支）。
    /// </summary>
    public static event Action<string, double>? Pressed;

    /// <summary>某一枚手柄键刚被按下（只认「按下那一帧」，按住不重复）：设置页捕获改键用。</summary>
    public static event Action<GamepadButton>? ButtonPressed;

    /// <summary>
    /// 震动反馈总开关（设置页「控制器」那枚开关）：关掉整段不碰马达。
    /// 默认开——按下有明显的落到手上的回执，比只看画面更像"手柄在用过"。
    /// </summary>
    public static bool HapticsEnabled { get; set; } = true;

    /// <summary>
    /// 按动作给一发震动。力度/时长按动作分档：翻条轻而短、点赞偏左马达、收藏偏右马达、
    /// 播放暂停两只一起给。150ms 内的重复请求直接丢掉——按住翻条时连发每 90ms 一发，
    /// 不挡的话手柄会一直嗡嗡响；一次按下只该给一下。
    /// </summary>
    public static void PlayHaptic(string action)
    {
        if (!HapticsEnabled || _loadFailed)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - _lastHapticTick < HapticDebounceMs)
        {
            return;
        }

        _lastHapticTick = now;

        (double left, double right, int ms) = action switch
        {
            "prev" or "next" => (0.32, 0.32, 90),
            "vol-up" or "vol-down" => (0.12, 0.12, 45),
            "pause" => (0.40, 0.40, 110),
            "like" => (0.65, 0.25, 150),
            "collect" => (0.25, 0.65, 150),
            "comment" => (0.35, 0.35, 90),
            _ => (0.22, 0.22, 70),
        };

        StartPulse(left, right, ms);
    }

    /// <summary>
    /// 快进 / 快退的震动：往哪边拨，就只有那一边的握把响——
    /// 前进（direction &gt; 0）＝右握把，回退＝左握把；
    /// 一次连续拨动里越拨越大（Base 起、每发 +Step、封顶 Max），停手或换向重头起。
    /// 按住连发每 90ms 一发，所以这条不走 150ms 那道防抖，另记 60ms。
    /// </summary>
    /// <param name="direction">+1 = 快进，-1 = 快退。</param>
    public static void PlaySeekHaptic(int direction)
    {
        if (!HapticsEnabled || _loadFailed)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - _lastSeekHapticTick < HapticSeekDebounceMs)
        {
            return;
        }

        _lastSeekHapticTick = now;

        // 同一次连续拨动才累加：停手 600ms 以上或换方向，从 Base 重新起
        bool sameBurst = direction == _seekDirection && now - _seekRampTick <= SeekRampResetMs;
        _seekRamp = sameBurst ? Math.Min(_seekRamp + SeekHapticStep, SeekHapticMax) : SeekHapticBase;
        _seekDirection = direction;
        _seekRampTick = now;

        double left = direction > 0 ? 0 : _seekRamp;
        double right = direction > 0 ? _seekRamp * SeekHapticRightGain : 0;

        StartPulse(left, right, HapticSeekMs);
    }

    /// <summary>起一发震动：先记状态，再当场推一帧（按下要有个立刻的回执，不等下一帧的 16ms）。</summary>
    private static void StartPulse(double left, double right, int ms)
    {
        long now = Environment.TickCount64;

        _hapticLeft = (ushort)(Math.Clamp(left, 0, 1) * HapticPeak);
        _hapticRight = (ushort)(Math.Clamp(right, 0, 1) * HapticPeak);
        _hapticStartTick = now;
        _hapticUntilTick = now + ms;
        _hapticRunning = true;

        ApplyHaptic(now);
    }

    /// <summary>
    /// 滚评论的一小格：很轻的对称 tick。滚动是连续动作，不该像按键那样一顿一顿；
    /// 50ms 节流让它跟着连发节拍走，又不会在推杆抖动时连成一片。
    /// </summary>
    public static void PlayScrollHaptic()
    {
        if (!HapticsEnabled || _loadFailed)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - _lastScrollHapticTick < ScrollHapticDebounceMs)
        {
            return;
        }

        _lastScrollHapticTick = now;
        StartPulse(0.10, 0.10, ScrollHapticMs);
    }

    /// <summary>
    /// 滚到顶/底的那一下"顶住"回执：比 tick 明显一档（双马达、更久），
    /// 但 300ms 节流——一直推着到底不该每 90ms 都震一次。
    /// </summary>
    public static void PlayScrollEdgeHaptic()
    {
        if (!HapticsEnabled || _loadFailed)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - _lastScrollEdgeTick < ScrollEdgeDebounceMs)
        {
            return;
        }

        _lastScrollEdgeTick = now;
        StartPulse(0.45, 0.45, 80);
    }

    /// <summary>
    /// 逐帧推一次震动：线性衰减到 0 收尾（比"整段恒速再猛地停"更像真手柄的回弹）。
    /// 只发给这一帧真读到的槽位；结束时把马达归零一次，之后安静。
    /// </summary>
    private static void ApplyHaptic(long now)
    {
        if (!_hapticRunning)
        {
            return;
        }

        double factor;
        if (now >= _hapticUntilTick)
        {
            factor = 0;
            _hapticRunning = false;
        }
        else
        {
            long total = Math.Max(1, _hapticUntilTick - _hapticStartTick);
            factor = Math.Clamp((_hapticUntilTick - now) / (double)total, 0, 1);
        }

        var vibration = new XInputVibration
        {
            LeftMotorSpeed = (ushort)(_hapticLeft * factor),
            RightMotorSpeed = (ushort)(_hapticRight * factor),
        };

        for (uint index = 0; index < 4; index++)
        {
            if (SlotConnected[index])
            {
                TrySetState(index, ref vibration);
            }
        }
    }

    /// <summary>把轮询线程拉起来；重复调用只换投递队列，不另起线程。</summary>
    public static void Attach(DispatcherQueue queue)
    {
        _queue = queue;

        if (_running)
        {
            return;
        }

        _running = true;
        _thread = new Thread(Pump)
        {
            IsBackground = true,
            Name = "gamepad",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
        App.Log("gamepad: 轮询线程已启动（XInput，主窗前台时才读）");
    }

    /// <summary>
    /// 整盘换映射表（启动装载、设置页改键都走这一口）：同一枚键被两条动作指着时，
    /// 表序在前的那条先占——默认表本身不重复，重复只可能来自手改的 json。
    /// </summary>
    public static void Apply(IReadOnlyList<(string Tag, GamepadButton Button)> bindings)
    {
        var tags = new string?[ButtonCount];
        var repeat = new bool[ButtonCount];

        foreach ((string tag, GamepadButton button) in bindings)
        {
            int index = (int)button;
            if (string.IsNullOrEmpty(tag) || tags[index] is not null)
            {
                continue;
            }

            tags[index] = tag;
            repeat[index] = IsRepeating(tag);
        }

        _tags = tags;
        _repeat = repeat;
        ResetHeld();
    }

    /// <summary>停轮询（主窗关掉时用）：线程是后台线程，自己醒来看到 <see cref="_running"/> 为假就退出。</summary>
    public static void Detach()
    {
        _running = false;
        StopHaptic();
        _queue = null;
        _thread = null;
        ResetHeld();
    }

    private static void Pump()
    {
        while (_running)
        {
            // 每帧直接问系统"前台是不是我们"，不用事件驱动的那份副本（会漏：小窗/对话框/托盘操作）
            bool active = ForegroundGate.IsOwnProcessForeground();

            if (active != _foregroundActive)
            {
                _foregroundActive = active;
                App.Log(active ? "gamepad: 程序在前台，开始读手柄" : "gamepad: 程序不在前台，暂停读手柄");
            }

            if (active)
            {
                try
                {
                    PollOnce();
                }
                catch (Exception ex)
                {
                    // 轮询线程里出的事不该把线程带走；记一笔就继续（下一帧照读）
                    App.Log("gamepad: 轮询异常：" + ex.Message);
                }
            }
            else
            {
                if (_connected)
                {
                    // 失焦期间按下的东西不算数：回来时不补发，也不残留"按住"
                    ResetHeld();
                }

                // 正在震的那一发当场掐掉：不能让它在别的程序里继续嗡嗡响
                StopHaptic();
            }

            Thread.Sleep(active ? ActivePollMs : IdlePollMs);
        }
    }

    /// <summary>立刻把马达归零（失焦、关窗时用）。这一发之后不会再推，直到下一次 <see cref="StartPulse"/>。</summary>
    private static void StopHaptic()
    {
        if (!_hapticRunning)
        {
            return;
        }

        _hapticRunning = false;
        var vibration = default(XInputVibration);

        for (uint index = 0; index < 4; index++)
        {
            if (SlotConnected[index])
            {
                TrySetState(index, ref vibration);
            }
        }
    }

    private static void PollOnce()
    {
        if (_loadFailed)
        {
            return;
        }

        // 先抓一份表：换表发生在 UI 线程，抓一份就不会读到"表换了、节拍还是旧的"
        string?[] tags = _tags;
        bool[] repeat = _repeat;

        long now = Environment.TickCount64;
        bool connected = false;
        ushort buttons = 0;
        byte leftTrigger = 0, rightTrigger = 0;
        short lx = 0, ly = 0, rx = 0, ry = 0;

        // 四路合并成一个输入面：通常只有一只手柄，多只同时插着也不打架
        for (uint index = 0; index < 4; index++)
        {
            XInputState state = default;
            if (!TryGetState(index, ref state))
            {
                SlotConnected[index] = false;
                continue;
            }

            connected = true;
            SlotConnected[index] = true;
            XInputGamepad pad = state.Gamepad;
            buttons |= pad.Buttons;
            leftTrigger = Math.Max(leftTrigger, pad.LeftTrigger);
            rightTrigger = Math.Max(rightTrigger, pad.RightTrigger);
            lx = AbsMax(lx, pad.ThumbLX);
            ly = AbsMax(ly, pad.ThumbLY);
            rx = AbsMax(rx, pad.ThumbRX);
            ry = AbsMax(ry, pad.ThumbRY);
        }

        if (connected != _connected)
        {
            _connected = connected;
            ResetHeld();
            App.Log(connected ? "gamepad: 手柄已连接" : "gamepad: 手柄已断开");
        }

        // 震动这一发该给谁、还该不该继续，逐帧在这里收尾（停发也要走一次，把马达归零）
        ApplyHaptic(now);

        if (!connected)
        {
            return;
        }

        // 一帧把十八枚键各算一次：绑了动作的发动作，没绑的也照样记"按下"（设置页捕获要听）
        int count = Math.Min(ButtonCount, Math.Min(tags.Length, repeat.Length));
        for (int i = 0; i < count; i++)
        {
            bool held = HeldOf(
                (GamepadButton)i, buttons, leftTrigger, rightTrigger, lx, ly, rx, ry, out double strength);

            Step(i, held, now, tags[i], repeat[i], strength);
        }
    }

    /// <summary>
    /// 这一帧这枚键按着没有，以及它的**模拟强度**（0..1）。
    /// 十字与左摇杆同一档（推摇杆＝按十字，见 <see cref="GamepadButton"/> 的注释），
    /// 右摇杆四向各算各的（默认给了音量那两条）。
    /// 强度只对摇杆推出来的方向有意义（＝推杆比例），十字键/按键一律 0——
    /// 调用方拿它区分"摇杆可变速"与"按键固定速度"。
    /// </summary>
    private static bool HeldOf(
        GamepadButton button,
        ushort buttons,
        byte leftTrigger,
        byte rightTrigger,
        short lx,
        short ly,
        short rx,
        short ry,
        out double strength)
    {
        strength = 0;

        switch (button)
        {
            case GamepadButton.A: return (buttons & XInputA) != 0;
            case GamepadButton.B: return (buttons & XInputB) != 0;
            case GamepadButton.X: return (buttons & XInputX) != 0;
            case GamepadButton.Y: return (buttons & XInputY) != 0;
            case GamepadButton.LB: return (buttons & XInputLeftShoulder) != 0;
            case GamepadButton.RB: return (buttons & XInputRightShoulder) != 0;
            case GamepadButton.LT: return leftTrigger >= TriggerThreshold;
            case GamepadButton.RT: return rightTrigger >= TriggerThreshold;
            case GamepadButton.View: return (buttons & XInputBack) != 0;
            case GamepadButton.Menu: return (buttons & XInputStart) != 0;

            // 十字四向：摇杆推过死区就算按着，强度＝推杆比例（0..1）；否则看十字键本身（强度 0）
            case GamepadButton.DPadUp:
                if (ly > StickThreshold)
                {
                    strength = StickStrength(ly);
                    return true;
                }

                return (buttons & XInputDPadUp) != 0;

            case GamepadButton.DPadDown:
                if (ly < -StickThreshold)
                {
                    strength = StickStrength(ly);
                    return true;
                }

                return (buttons & XInputDPadDown) != 0;

            case GamepadButton.DPadLeft:
                if (lx < -StickThreshold)
                {
                    strength = StickStrength(lx);
                    return true;
                }

                return (buttons & XInputDPadLeft) != 0;

            case GamepadButton.DPadRight:
                if (lx > StickThreshold)
                {
                    strength = StickStrength(lx);
                    return true;
                }

                return (buttons & XInputDPadRight) != 0;

            // 右摇杆只有摇杆这一路，四向都是模拟量
            case GamepadButton.RSUp:
                if (ry > StickThreshold)
                {
                    strength = StickStrength(ry);
                    return true;
                }

                return false;

            case GamepadButton.RSDown:
                if (ry < -StickThreshold)
                {
                    strength = StickStrength(ry);
                    return true;
                }

                return false;

            case GamepadButton.RSLeft:
                if (rx < -StickThreshold)
                {
                    strength = StickStrength(rx);
                    return true;
                }

                return false;

            case GamepadButton.RSRight:
                if (rx > StickThreshold)
                {
                    strength = StickStrength(rx);
                    return true;
                }

                return false;

            default:
                return false;
        }
    }

    /// <summary>摇杆量 → 0..1 的推杆比例（线性：刚好过死区约 0.45，推到底 1.0）。</summary>
    private static double StickStrength(short value) =>
        Math.Clamp(Math.Abs((int)value) / (double)short.MaxValue, 0, 1);

    /// <summary>
    /// 一枚键的这一帧：刚按下那一帧立刻发一次，并把「按下的是哪一枚」告诉捕获方；
    /// 按住不放按节拍连发（只给翻条/进度/音量）；松开就把节拍清掉，下次按下重新从"立刻发"算起。
    /// </summary>
    private static void Step(int index, bool held, long now, string? tag, bool repeat, double strength)
    {
        if (!held)
        {
            HeldSince[index] = -1;
            return;
        }

        bool firstPress = HeldSince[index] < 0;
        if (firstPress)
        {
            HeldSince[index] = now;
            LastEmit[index] = now;
            RaiseButton((GamepadButton)index);
        }

        if (tag is null)
        {
            return;
        }

        if (firstPress)
        {
            Emit(tag, strength);
            return;
        }

        if (!repeat
            || now - HeldSince[index] < RepeatDelayMs
            || now - LastEmit[index] < RepeatIntervalMs)
        {
            return;
        }

        LastEmit[index] = now;
        Emit(tag, strength);
    }

    private static void Emit(string action, double strength)
    {
        DispatcherQueue? queue = _queue;
        if (queue is null)
        {
            return;
        }

        queue.TryEnqueue(() =>
        {
            try
            {
                Pressed?.Invoke(action, strength);
            }
            catch (Exception ex)
            {
                App.Log("gamepad: " + action + " 处理失败：" + ex.Message);
            }
        });
    }

    private static void RaiseButton(GamepadButton button)
    {
        DispatcherQueue? queue = _queue;
        if (queue is null || ButtonPressed is null)
        {
            return;
        }

        queue.TryEnqueue(() =>
        {
            try
            {
                ButtonPressed?.Invoke(button);
            }
            catch (Exception ex)
            {
                App.Log("gamepad: 捕获 " + button + " 失败：" + ex.Message);
            }
        });
    }

    /// <summary>翻条 / 进度 / 音量这六枚按住要连发；点赞收藏这类连发只会误触。</summary>
    private static bool IsRepeating(string tag) => tag
        is "prev" or "next" or "seek-back" or "seek-fwd" or "vol-up" or "vol-down";

    private static void ResetHeld()
    {
        for (int i = 0; i < HeldSince.Length; i++)
        {
            HeldSince[i] = -1;
        }
    }

    private static short AbsMax(short a, short b) => Math.Abs((int)a) >= Math.Abs((int)b) ? a : b;

    private static string?[] DefaultTags()
    {
        var tags = new string?[ButtonCount];
        foreach ((string tag, GamepadButton button) in GamepadActions.Defaults)
        {
            tags[(int)button] = tag;
        }

        return tags;
    }

    private static bool[] DefaultRepeats()
    {
        var repeat = new bool[ButtonCount];
        foreach ((string tag, GamepadButton button) in GamepadActions.Defaults)
        {
            repeat[(int)button] = IsRepeating(tag);
        }

        return repeat;
    }

    private static long[] Filled(long value)
    {
        var array = new long[ButtonCount];
        Array.Fill(array, value);
        return array;
    }

    /// <summary>
    /// 读一路手柄：0 = 有设备，其余（典型 1167 = 该槽没插）都算没读到。
    /// 缺 xinput1_4.dll 时只记一次日志并整体停用——本仓目标下限 Win10 19041 都带这枚，
    /// 真缺说明镜像被剥过，再逐帧试也是白试。
    /// </summary>
    private static bool TryGetState(uint index, ref XInputState state)
    {
        try
        {
            return XInputGetState(index, ref state) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _loadFailed = true;
            App.Log("gamepad: xinput1_4.dll 不可用（" + ex.GetType().Name + "），手柄停用");
            return false;
        }
    }

    /// <summary>把这一发震动送到某一路手柄上；失败不重试（下一帧还有机会，或者设备就是没有）。</summary>
    private static void TrySetState(uint index, ref XInputVibration vibration)
    {
        try
        {
            XInputSetState(index, ref vibration);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _loadFailed = true;
            App.Log("gamepad: xinput1_4.dll 不可用（" + ex.GetType().Name + "），震动停用");
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct XInputVibration
    {
        public ushort LeftMotorSpeed;
        public ushort RightMotorSpeed;
    }

    [System.Runtime.InteropServices.DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(uint userIndex, ref XInputState state);

    [System.Runtime.InteropServices.DllImport("xinput1_4.dll")]
    private static extern uint XInputSetState(uint userIndex, ref XInputVibration vibration);

#endif
}
