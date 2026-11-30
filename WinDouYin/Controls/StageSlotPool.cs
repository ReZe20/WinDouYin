using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Dispatching;
using WinDouYin.Memory;
using WinDouYin.Service;
using WinDouYin.Views;

namespace WinDouYin.Controls;

/// <summary>槽位在轮转里的角色。只有 Current 的会话不允许被淘汰。</summary>
internal enum StageSlotRole
{
    /// <summary>空着，可以被下一条装载复用。</summary>
    Idle,

    /// <summary>台前这条（唯一）。</summary>
    Current,

    /// <summary>轮转方向上的下一条（停在后台页首帧，换台直接接管）。</summary>
    Ahead,

    /// <summary>轮转方向上的上一条（暂停留存，回滑优先恢复）。</summary>
    Behind,
}

/// <summary>
/// 一枚 mpv 播放槽：一条 mpv 会话（MpvStageBackend）＋ 它当前装载的文件。
///
/// 槽不属于任何一页。它可以在前台页、后台页、预载面（这一段只出首帧、不上屏）
/// 或完全脱手（暂停，位置留着）之间搬家；搬的时候只换出画口，不重开文件。
/// </summary>
internal sealed class StageSlot(int id, MpvStageBackend backend)
{
    public int Id { get; } = id;

    public MpvStageBackend Backend { get; } = backend;

    /// <summary>当前挂在哪一页（null＝不在页上）。</summary>
    public VideoPage? Page { get; set; }

    /// <summary>挂在 <see cref="StageSlotPool.PreloadSurface"/> 上（容量 3 的上一条预载）。</summary>
    public bool OnPreloadSurface { get; set; }

    /// <summary>这条会话当前装的是哪一条（条目 Id，不是 URL：同一条可能换清晰度）。</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>当前装载的地址（mpv 口径；停掉/换条时由装载动作更新）。</summary>
    public string Url { get; set; } = string.Empty;

    public StageSlotRole Role { get; set; } = StageSlotRole.Idle;

    public long LastUsedMs { get; set; } = Environment.TickCount64;

    public bool Disposed { get; set; }

    /// <summary>预载首帧到了要把这一条暂停住时挂的回调（上台/停用时摘掉）。</summary>
    public Action<string>? PreloadHandler { get; set; }

    /// <summary>被小窗接管的会话不能被抽走。</summary>
    public bool Pinned => Page?.IsPinnedToMini == true;
}

/// <summary>
/// 推荐页的 mpv 槽位池（2026-11-26）。容量按内存档位：省内存 1 / 均衡 2 / 宽松 3，
/// 压力上来先丢 Behind 再停 Ahead（见 <see cref="PressureCapacity"/>）。
///
/// 为什么要有池：一轮播放优化把「幕布首帧」做成了后台抓帧/扫描，会话仍每页一枚，
/// 低档也一样；本轮反过来——省掉的正是会话本身。页面是壳，槽才是资源：
/// 一个槽＝一条 mpv 会话 + 解码/出画资源，页面没领到槽就不建会话。
///
/// 槽在页面之间搬家用 <see cref="AttachSlotToPage"/>：只换出画口，不重开文件；
/// 槽暂时不用时 <see cref="ParkDetached"/> 把它暂停在原位，回滑时同一份缓冲还在。
/// </summary>
internal sealed class StageSlotPool
{
    private readonly Func<MpvStageBackend> _backendFactory;
    private readonly List<StageSlot> _slots = [];
    private int _nextId = 1;

    /// <summary>容量 3 时给「上一条」预载首帧用的小画口（2×2，透明）。没有就退化成暂停留存。</summary>
    public MpvAnglePresenter? PreloadSurface { get; }

    public StageSlotPool(DispatcherQueue ui, MpvAnglePresenter? preloadSurface)
        : this(preloadSurface, () => new MpvStageBackend(ui))
    {
    }

    /// <summary>探针用：后端由外部工厂造（不碰 DispatcherQueue/XAML），策略本身还是这份代码。</summary>
    internal StageSlotPool(MpvAnglePresenter? preloadSurface, Func<MpvStageBackend> backendFactory)
    {
        _backendFactory = backendFactory;
        PreloadSurface = preloadSurface;
        Capacity = Clamp(MemoryHost.SlotCapacity);

#if HAS_UNO
        // Skia 档的 MpvAnglePresenter 已接 MpvFrameHost SW 出画，槽位池可以启用。
        bool mfForced = false;
        Enabled = ProbeMpv();
#else
        bool mfForced = string.Equals(Environment.GetEnvironmentVariable("WDY_PLAYBACK_BACKEND"), "mf",
            StringComparison.OrdinalIgnoreCase);
        Enabled = !mfForced && ProbeMpv();
#endif
        MfLog.Write($"slot: 池就绪 · 容量 {Capacity} · 现有 0 · mpv="
            + (mfForced ? "被 WDY_PLAYBACK_BACKEND=mf 关掉（推荐页退回每页自建）"
                : Enabled ? "可用" : "不可用（推荐页退回每页自建）"));
    }

    /// <summary>当前允许同时存活的 mpv 会话上限。</summary>
    public int Capacity { get; private set; }

    /// <summary>libmpv 在这台机器上能不能建起来；不能就整条池化路线关掉。</summary>
    public bool Enabled { get; }

    public int Count => _slots.Count(s => !s.Disposed);

    public IReadOnlyList<StageSlot> Slots => _slots;

    public StageSlot? FindByItem(string itemId)
    {
        if (itemId.Length == 0)
        {
            return null;
        }

        return _slots.FirstOrDefault(s => !s.Disposed && !s.Pinned
            && string.Equals(s.ItemId, itemId, StringComparison.Ordinal));
    }

    /// <summary>找一个不在排除名单里的槽（优先空槽、其次 Behind、再其次不在页上的会话）。</summary>
    public StageSlot? FindSlotOtherThan(params StageSlot?[] exclude)
    {
        return _slots
            .Where(s => !s.Disposed && !exclude.Contains(s) && !s.Pinned)
            .OrderBy(s => s.Role == StageSlotRole.Idle ? 0
                : s.Role == StageSlotRole.Behind ? 1
                : s.Page is null ? 2
                : 3)
            .ThenBy(s => s.LastUsedMs)
            .FirstOrDefault();
    }

    /// <summary>
    /// 领一枚槽：先复用手上的空槽；没有空槽又没到容量就新建；到容量就淘汰最旧的非 Current
    /// （轮转时那条上一条先走，再轮到下一条预载——淘汰顺序与内存降级同一条）。
    /// </summary>
    public StageSlot? Acquire(string reason)
    {
        StageSlot? idle = _slots
            .Where(s => !s.Disposed && s.Role == StageSlotRole.Idle && s.Page is null && !s.Pinned)
            .OrderBy(s => s.LastUsedMs)
            .FirstOrDefault();
        if (idle is not null)
        {
            MfLog.Write($"slot: 复用空槽 #{idle.Id} · {reason} · 现有 {Count}/{Capacity}");
            return idle;
        }

        if (Count < Capacity)
        {
            return Create(reason);
        }

        StageSlot? victim = _slots
            .Where(s => !s.Disposed && !s.Pinned && s.Role is StageSlotRole.Behind or StageSlotRole.Idle)
            .OrderBy(s => s.LastUsedMs)
            .FirstOrDefault();

        if (victim is null)
        {
            MfLog.Write($"slot: 容量 {Capacity} 已满，没有可淘汰的槽（{reason}）");
            return null;
        }

        MfLog.Write($"slot: 淘汰 #{victim.Id}（旧角色 {victim.Role}）→ 复用 · {reason}");
        StopAndIdle(victim);
        return victim;
    }

    /// <summary>把槽接到页上：只换出画口；页面上原有的会话先摘掉（不销毁）。</summary>
    public void AttachSlotToPage(StageSlot slot, VideoPage page)
    {
        if (slot.Disposed)
        {
            return;
        }

        if (slot.Pinned && !ReferenceEquals(slot.Page, page))
        {
            MfLog.Write($"slot: #{slot.Id} 被小窗接管，不能挪到别的页");
            return;
        }

        RemovePreloadHandler(slot);
        if (slot.OnPreloadSurface)
        {
            slot.Backend.AttachAngleSink(null);
            slot.OnPreloadSurface = false;
        }

        if (slot.Page is { } old && !ReferenceEquals(old, page))
        {
            ParkHostPage(slot);
            old.DropBackend();
            slot.Page = null;
        }

        slot.Page = page;
        slot.LastUsedMs = Environment.TickCount64;
        page.AttachBackend(slot.Backend, slot.Url);
        MfLog.Write($"slot: #{slot.Id} → 页 · 角色 {slot.Role} · {Stub(slot.Url)}");
    }

    /// <summary>把槽从页上摘下来（页会先被停放，见 VideoPage.ParkForSlotMove）。</summary>
    public void DetachFromPage(StageSlot slot)
    {
        if (slot.Disposed || slot.Page is not { } page)
        {
            return;
        }

        if (slot.Pinned)
        {
            MfLog.Write($"slot: #{slot.Id} 被小窗接管，不能从页上摘下");
            return;
        }

        page.DropBackend();
        slot.Page = null;
        slot.LastUsedMs = Environment.TickCount64;
        MfLog.Write($"slot: #{slot.Id} ← 页 · 停在 {Stub(slot.Url)}");
    }

    /// <summary>暂停留存（不上屏、不出声）：回滑时同一份文件还在，位置不动。</summary>
    public void ParkDetached(StageSlot slot)
    {
        if (slot.Disposed || slot.Pinned)
        {
            return;
        }

        RemovePreloadHandler(slot);
        ParkHostPage(slot);
        DetachFromPage(slot);
        slot.Backend.AttachAngleSink(null);
        slot.OnPreloadSurface = false;
        slot.Backend.SetAudioEnabled(false);
        try
        {
            slot.Backend.Pause();
        }
        catch (Exception ex)
        {
            MfLog.Write($"slot: 停放 #{slot.Id} 暂停失败 {ex.GetType().Name} · {ex.Message}");
        }

        slot.LastUsedMs = Environment.TickCount64;
        MfLog.Write($"slot: #{slot.Id} 停放（{slot.Role}）· {Stub(slot.Url)}");
    }

    /// <summary>挂到小预载面（容量 3 的上一条要出首帧才能 HOLD 在那儿）。</summary>
    public void ParkOnPreload(StageSlot slot)
    {
        if (slot.Disposed || slot.Pinned)
        {
            return;
        }

        ParkHostPage(slot);
        DetachFromPage(slot);
        if (PreloadSurface is null)
        {
            ParkDetached(slot);
            return;
        }

        slot.Backend.AttachAngleSink(PreloadSurface);
        slot.OnPreloadSurface = true;
        slot.Backend.SetAudioEnabled(false);
        MfLog.Write($"slot: #{slot.Id} → 预载面（{slot.Role}）· {Stub(slot.Url)}");
    }

    /// <summary>
    /// 在预载面上装一条「上一条」并停在首帧：它不会出到舞台上，只把缓冲与解码先做好。
    /// 首帧到了就 Pause，占住的内存只是这一条 mpv 会话的缓存。
    /// </summary>
    public void Preload(StageSlot slot, string itemId, string url)
    {
        if (slot.Disposed || slot.Pinned || url.Length == 0)
        {
            return;
        }

        slot.ItemId = itemId;
        slot.Url = url;
        RemovePreloadHandler(slot);
        if (PreloadSurface is null)
        {
            MfLog.Write($"slot: 没有预载面，#{slot.Id} 只暂停装到 {Stub(url)}");
            slot.Backend.AttachAngleSink(null);
            slot.OnPreloadSurface = false;
            slot.Backend.SetAudioEnabled(false);
            try
            {
                // 没有有效出画面：只下发“暂停装载”，不 Open+Play 去换一次无意义的起播。
                slot.Backend.Open(url, 0, StagePlayIntent.Standby);
            }
            catch (Exception ex)
            {
                MfLog.Write($"slot: 预载 #{slot.Id} 失败 {ex.GetType().Name} · {ex.Message}");
            }

            return;
        }

        slot.Backend.AttachAngleSink(PreloadSurface);
        slot.OnPreloadSurface = true;
        slot.Backend.SetAudioEnabled(false);

        void OnFirst(string opened)
        {
            if (slot.Disposed || !string.Equals(opened, url, StringComparison.Ordinal))
            {
                return;
            }

            RemovePreloadHandler(slot);
            // 装载本身就是 pause=yes / aid=no：首帧到位后不需要再补一次 Pause
            // （那次同步 pause 正是把前台出画顶出空档的来源，计划 §2.1）。
            MfLog.Write($"slot: 预载首帧到位 #{slot.Id} · {Stub(url)}");
        }

        slot.PreloadHandler = OnFirst;
        slot.Backend.FirstFrame += OnFirst;
        slot.LastUsedMs = Environment.TickCount64;
        slot.Backend.Open(url, 0, StagePlayIntent.Standby);
        MfLog.Write($"slot: 预载上一条 #{slot.Id} · {Stub(url)}");
    }

    /// <summary>停掉文件但留着会话（空槽可被下一条复用，不用重建 mpv）。</summary>
    public void StopAndIdle(StageSlot slot)
    {
        if (slot.Disposed || slot.Pinned)
        {
            return;
        }

        RemovePreloadHandler(slot);
        ParkHostPage(slot);
        DetachFromPage(slot);
        slot.Backend.AttachAngleSink(null);
        slot.OnPreloadSurface = false;
        slot.Backend.SetAudioEnabled(false);
        try
        {
            slot.Backend.Stop();
        }
        catch (Exception ex)
        {
            MfLog.Write($"slot: #{slot.Id} 停文件失败 {ex.GetType().Name} · {ex.Message}");
        }

        slot.ItemId = string.Empty;
        slot.Url = string.Empty;
        slot.Role = StageSlotRole.Idle;
        slot.LastUsedMs = Environment.TickCount64;
    }

    /// <summary>停掉所有不在保留名单里的槽的文件（会话留着做空槽）。</summary>
    public void StopExtraSlots(params StageSlot?[] keep)
    {
        foreach (StageSlot slot in _slots)
        {
            if (slot.Disposed || slot.Pinned || keep.Contains(slot))
            {
                continue;
            }

            if (slot.Role != StageSlotRole.Idle || slot.ItemId.Length > 0)
            {
                MfLog.Write($"slot: 收掉多余槽 #{slot.Id}（{slot.Role}）");
            }

            StopAndIdle(slot);
        }
    }

    /// <summary>档位改了 / 压力上来了：缩容量，先丢 Behind，再停 Ahead。</summary>
    public void SetCapacity(int capacity)
    {
        int next = Clamp(capacity);
        if (next != Capacity)
        {
            MfLog.Write($"slot: 容量 {Capacity} → {next}");
            Capacity = next;
        }

        Trim();
    }

    /// <summary>
    /// 容量不变、但页上刚摘下来的槽还没释放时，用它再压一次。
    /// （<see cref="SetCapacity"/> 在容量没变时不能直接早退——那样「先摘页、再缩容」的第二拍就永远不释放。）
    /// </summary>
    public void Trim()
    {
        while (Count > Capacity)
        {
            StageSlot? victim = _slots
                .Where(s => !s.Disposed && !s.Pinned && s.Role is StageSlotRole.Behind or StageSlotRole.Idle)
                .OrderBy(s => s.LastUsedMs)
                .FirstOrDefault();

            victim ??= _slots
                .Where(s => !s.Disposed && !s.Pinned && s.Role == StageSlotRole.Ahead && s.Page is null)
                .OrderBy(s => s.LastUsedMs)
                .FirstOrDefault();

            if (victim is null)
            {
                MfLog.Write($"slot: 想缩到 {Capacity}，但剩下的槽都在用（{Describe()}）");
                break;
            }

            MfLog.Write($"slot: 降档释放 #{victim.Id}（{victim.Role}）");
            DisposeSlot(victim);
        }
    }

    /// <summary>
    /// 压力口径的容量：预算 + 300MB 以内不缩；越线缩一格；Severe 缩到 1。
    /// 和旧的预载闸门同一条线（均衡 800 + 300 = 1100），只是把「停预载」换成了「退槽」。
    /// </summary>
    public int PressureCapacity() => PressureCapacity(Capacity);

    /// <summary>
    /// 按**当前**容量再压一格：进程越预算 +300MB 时，3→2、2→1（Severe 直接 1）。
    /// 巡检器每 2 秒看一次，连续两拍越线才真退，避免一次解码峰值把槽来回开关。
    /// </summary>
    public int PressureCapacity(int current)
    {
        int cap = Clamp(MemoryHost.SlotCapacity);
        if (MemoryGovernor.Severe)
        {
            return 1;
        }

        long limit = MemoryGovernor.HighBytes + 300L * 1024 * 1024;
        if (MemoryGovernor.ProcessBytes <= limit)
        {
            return cap;
        }

        return Math.Max(1, Math.Min(current - 1, cap - 1));
    }

    /// <summary>离场/整页释放：所有槽一起还回去（被小窗接管的那枚除外）。</summary>
    public void DisposeAll()
    {
        foreach (StageSlot slot in _slots.ToArray())
        {
            if (slot.Pinned)
            {
                MfLog.Write($"slot: #{slot.Id} 被小窗接管，离场不释放");
                continue;
            }

            DisposeSlot(slot);
        }

        MfLog.Write($"slot: 池已清空 · 现有 {Count}");
    }

    public string Describe()
    {
        if (_slots.Count == 0)
        {
            return "无槽";
        }

        return string.Join(" · ", _slots.Where(s => !s.Disposed).Select(s =>
            $"#{s.Id}:{s.Role}{(s.Page is null ? string.Empty : "·页")}{(s.OnPreloadSurface ? "·预载" : string.Empty)}"));
    }

    private StageSlot? Create(string reason)
    {
        try
        {
            var backend = _backendFactory();
            var slot = new StageSlot(_nextId++, backend);
            _slots.Add(slot);
            MfLog.Write($"slot: 建槽 #{slot.Id} · 现有 {Count}/{Capacity} · {reason}");
            return slot;
        }
        catch (Exception ex)
        {
            MfLog.Write("slot: 建槽失败 " + ex.GetType().Name + " · " + ex.Message);
            return null;
        }
    }

    private void DisposeSlot(StageSlot slot)
    {
        if (slot.Disposed)
        {
            return;
        }

        if (slot.Pinned)
        {
            return;
        }

        RemovePreloadHandler(slot);
        ParkHostPage(slot);
        DetachFromPage(slot);
        slot.Backend.AttachAngleSink(null);
        try
        {
            slot.Backend.Stop();
        }
        catch
        {
            /* 会话已坏也照常 Dispose */
        }

        try
        {
            slot.Backend.Dispose();
        }
        catch (Exception ex)
        {
            MfLog.Write($"slot: 释放 #{slot.Id} 抛了 {ex.GetType().Name} · {ex.Message}");
        }

        slot.Disposed = true;
        slot.Role = StageSlotRole.Idle;
        slot.ItemId = string.Empty;
        slot.Url = string.Empty;
        _slots.Remove(slot);
        MfLog.Write($"slot: 释放 #{slot.Id} · 现有 {Count}/{Capacity}");
    }

    /// <summary>槽要离开这一页时先把页收拾成拆台态（停表、收 SMTC、松 UI 账），再摘后端。</summary>
    private static void ParkHostPage(StageSlot slot)
    {
        if (slot.Page is { } page && !page.IsTornDown && !page.IsPinnedToMini)
        {
            page.ParkForSlotMove();
        }
    }

    private void RemovePreloadHandler(StageSlot slot)
    {
        if (slot.PreloadHandler is { } handler)
        {
            slot.Backend.FirstFrame -= handler;
            slot.PreloadHandler = null;
        }
    }

    /// <summary>启动探针：先建一条再销毁，确认 libmpv 在这台机器上可用。建不起来就整条池化路线关掉。</summary>
    private bool ProbeMpv()
    {
        try
        {
            using MpvStageBackend probe = _backendFactory();
            MfLog.Write("slot: mpv 启动探针通过 · " + WinDouYin.Mpv.MpvClient.LoadedLibraryPath);
            return true;
        }
        catch (Exception ex)
        {
            MfLog.Write("slot: mpv 启动探针失败，推荐页退回每页自建 · "
                + ex.GetType().Name + " · " + ex.Message);
            return false;
        }
    }

    private static int Clamp(int capacity) => Math.Clamp(capacity, 1, 3);

    private static string Stub(string url)
    {
        int cut = url.IndexOf('?', StringComparison.Ordinal);
        string bare = cut > 0 ? url[..cut] : url;
        return bare.Length > 80 ? bare[..80] + "…" : bare;
    }
}