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
/// 只在主窗在前台时读（<see cref="NotificationState.WindowActive"/>）：用户在别的程序里打游戏时，
/// 手柄不该还在拨我们的视频。窗口失焦期间按下的键不算数，回来也补不上。
/// </para>
/// <para>
/// Skia/Uno 档没有 XInput 这一套，整段退成空桩（与 <see cref="GlobalHotkeys"/> 同一写法）。
/// </para>
/// </summary>
public static class GamepadInput
{
#if HAS_UNO

    /// <summary>某个动作被拨出（Skia 档恒不触发，仅为公共面与 Windows 档对齐）。</summary>
    public static event Action<string>? Pressed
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


    /// <summary>
    /// xinput1_4.dll 只在第一次真要读的时候试装：老系统/被剥离的镜像里没有这枚时，
    /// 手柄整块安静地不可用，而不是让启动就抛 DllNotFoundException。
    /// </summary>
    private static bool _loadFailed;

    /// <summary>某个动作被拨出：UI 线程上抛，动作名见 <see cref="GamepadActions"/>。连发会重复来。</summary>
    public static event Action<string>? Pressed;

    /// <summary>某一枚手柄键刚被按下（只认「按下那一帧」，按住不重复）：设置页捕获改键用。</summary>
    public static event Action<GamepadButton>? ButtonPressed;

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
        _queue = null;
        _thread = null;
        ResetHeld();
    }

    private static void Pump()
    {
        while (_running)
        {
            bool active = NotificationState.WindowActive;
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
            else if (_connected)
            {
                // 失焦期间按下的东西不算数：回来时不补发，也不残留"按住"
                ResetHeld();
            }

            Thread.Sleep(active ? ActivePollMs : IdlePollMs);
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
                continue;
            }

            connected = true;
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

        if (!connected)
        {
            return;
        }

        // 一帧把十八枚键各算一次：绑了动作的发动作，没绑的也照样记"按下"（设置页捕获要听）
        int count = Math.Min(ButtonCount, Math.Min(tags.Length, repeat.Length));
        for (int i = 0; i < count; i++)
        {
            Step(
                i,
                IsHeld((GamepadButton)i, buttons, leftTrigger, rightTrigger, lx, ly, rx, ry),
                now,
                tags[i],
                repeat[i]);
        }
    }

    /// <summary>
    /// 这一帧这枚键按着没有。十字与左摇杆同一档（推摇杆＝按十字，见 <see cref="GamepadButton"/> 的注释），
    /// 右摇杆四向各算各的（默认给了音量那两条）。
    /// </summary>
    private static bool IsHeld(
        GamepadButton button,
        ushort buttons,
        byte leftTrigger,
        byte rightTrigger,
        short lx,
        short ly,
        short rx,
        short ry) => button switch
    {
        GamepadButton.A => (buttons & XInputA) != 0,
        GamepadButton.B => (buttons & XInputB) != 0,
        GamepadButton.X => (buttons & XInputX) != 0,
        GamepadButton.Y => (buttons & XInputY) != 0,
        GamepadButton.LB => (buttons & XInputLeftShoulder) != 0,
        GamepadButton.RB => (buttons & XInputRightShoulder) != 0,
        GamepadButton.LT => leftTrigger >= TriggerThreshold,
        GamepadButton.RT => rightTrigger >= TriggerThreshold,
        GamepadButton.View => (buttons & XInputBack) != 0,
        GamepadButton.Menu => (buttons & XInputStart) != 0,
        GamepadButton.DPadUp => (buttons & XInputDPadUp) != 0 || ly > StickThreshold,
        GamepadButton.DPadDown => (buttons & XInputDPadDown) != 0 || ly < -StickThreshold,
        GamepadButton.DPadLeft => (buttons & XInputDPadLeft) != 0 || lx < -StickThreshold,
        GamepadButton.DPadRight => (buttons & XInputDPadRight) != 0 || lx > StickThreshold,
        GamepadButton.RSUp => ry > StickThreshold,
        GamepadButton.RSDown => ry < -StickThreshold,
        GamepadButton.RSLeft => rx < -StickThreshold,
        GamepadButton.RSRight => rx > StickThreshold,
        _ => false,
    };

    /// <summary>
    /// 一枚键的这一帧：刚按下那一帧立刻发一次，并把「按下的是哪一枚」告诉捕获方；
    /// 按住不放按节拍连发（只给翻条/进度/音量）；松开就把节拍清掉，下次按下重新从"立刻发"算起。
    /// </summary>
    private static void Step(int index, bool held, long now, string? tag, bool repeat)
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
            Emit(tag);
            return;
        }

        if (!repeat
            || now - HeldSince[index] < RepeatDelayMs
            || now - LastEmit[index] < RepeatIntervalMs)
        {
            return;
        }

        LastEmit[index] = now;
        Emit(tag);
    }

    private static void Emit(string action)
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
                Pressed?.Invoke(action);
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

    [System.Runtime.InteropServices.DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(uint userIndex, ref XInputState state);

#endif
}
