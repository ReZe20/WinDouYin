using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinDouYin.Service;

/// <summary>
/// 本机使用账本：按天累计“内容实际播放了多久”，给本人主页的使用热力图用。
///
/// 落盘走 Windows DPAPI（<c>CryptProtectData</c>，当前用户 + 本应用熵），文件是
/// <c>%LOCALAPPDATA%\WinDouYin\usage.&lt;账号&gt;.dat</c>：不是明文，手改一个字节就解不开；拷到别的
/// 用户/机器上也解不开。**按抖音 uid 分账**：换号读各自那份，密文里还记着账号标识，
/// 把 A 号的文件改名成 B 号的会被认出来。
/// 它只挡“随手改”，不是防伪的终点——同一个 Windows 账号下写脚本重新调 DPAPI、或者直接改程序，
/// 仍然能伪造；真删掉文件也拦不住（用户点名：真想改不拦着）。要真正不可伪造只能服务端签名。
///
/// 账号侧 <c>history/read</c> 虽然能读，但一页 20 条、按观看时间翻页，补一年要几千发，
/// 所以历史不做回填，从本版本开始按天累计。
///
/// 记的是墙钟播放时间（倍速按实际耗时算），暂停、缓冲、幕外候场都不进账；
/// 视频和图文 BGM 都算，时长比“看了几条”更能反映长视频与短视频的差别。
/// </summary>
internal static class UsageStore
{
    /// <summary>账本格式版本：1 存的是“条数”，2 起存“秒数”，两种单位不能混着算。</summary>
    private const int CurrentVersion = 2;

    private static readonly object Gate = new();
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    /// <summary>分账之前的单本账本：第一次给某个账号建账时接过去，之后不再使用。</summary>
    private static readonly string LegacyLedgerPath = Path.Combine(FolderPath, "usage.dat");

    /// <summary>更早的明文账本：只在升级时清掉，不读、不导入（能随手改的格式不能当可信输入）。</summary>
    private static readonly string LegacyPlainPath = Path.Combine(FolderPath, "usage.json");

    /// <summary>DPAPI 的附加熵：把这个密文绑到本应用，别的程序只拿到当前用户也解不出来。</summary>
    private static readonly byte[] Entropy = SHA256.HashData(Encoding.UTF8.GetBytes("WinDouYin.UsageStore.v2"));

    /// <summary>最多留一年多一点；滚出去的日期不再占文件。</summary>
    private const int RetainDays = 400;

    /// <summary>两次落盘至少隔这么久：记账是每秒都在加的，不能每一拍都写文件。</summary>
    private const long SaveIntervalMs = 15000;

    private const int CryptProtectUiForbidden = 0x1;

    private static UsageLog? _log;
    private static bool _loaded;
    private static long _lastSaveMs;

    /// <summary>当前账本属于哪个账号：uid 的哈希前 16 位。空串 = 没登录，不记账也不读盘。</summary>
    private static string _accountKey = string.Empty;

    /// <summary>
    /// 盘上那份账本没能通过校验（被改过、损坏、或从别的用户/机器拷来），本次运行已按空账本重来。
    /// 热力图拿它出一句提示，别把“被改过”静默演成“本来就没记”。
    /// </summary>
    public static bool RecordRejected { get; private set; }

    internal sealed class UsageLog
    {
        public int Version { get; set; } = CurrentVersion;

        /// <summary>账本归属（uid 的哈希前 16 位）：文件名与这里对不上就不认，防止两个号的账本对调。</summary>
        public string Account { get; set; } = string.Empty;

        /// <summary>yyyy-MM-dd → 当天累计播放秒数。</summary>
        public Dictionary<string, double> Days { get; set; } = [];
    }

    /// <summary>
    /// 切换账本归属（登录/换号/退出时调）。同一个号重复调是空操作；
    /// 换号会先把旧号还没落盘的秒数写掉，再按新号重新装盘。
    /// </summary>
    public static void SetAccount(string uid)
    {
        string key = uid.Length == 0 ? string.Empty : KeyOf(uid);
        lock (Gate)
        {
            if (string.Equals(_accountKey, key, StringComparison.Ordinal))
            {
                return;
            }

            if (_loaded)
            {
                SaveLocked(LoadLocked());   // 用旧 key 的路径落盘
            }

            _accountKey = key;
            _log = null;
            _loaded = false;
            _lastSaveMs = 0;
            RecordRejected = false;
        }
    }

    /// <summary>累计一段实际播放时间（调用方按播放状态自己折算）。没登录就不记账。</summary>
    public static void AddWatch(TimeSpan span)
    {
        double seconds = span.TotalSeconds;
        if (seconds <= 0)
        {
            return;
        }

        lock (Gate)
        {
            if (_accountKey.Length == 0)
            {
                return;
            }

            UsageLog log = LoadLocked();
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            log.Days[today] = log.Days.GetValueOrDefault(today) + seconds;
            PruneLocked(log);

            long now = Environment.TickCount64;
            if (now - _lastSaveMs >= SaveIntervalMs)
            {
                SaveLocked(log);
                _lastSaveMs = now;
            }
        }
    }

    /// <summary>把内存里的账本立刻落盘（拆台/离场时调，别把最后十几秒丢了）。</summary>
    public static void Flush()
    {
        lock (Gate)
        {
            if (!_loaded || _accountKey.Length == 0)
            {
                return;   // 这一程什么都没记过，不必凭拆台造一份空账本
            }

            SaveLocked(LoadLocked());
            _lastSaveMs = Environment.TickCount64;
        }
    }

    /// <summary>给热力图取一份只读快照（yyyy-MM-dd → 秒）；没登录时是空的。</summary>
    public static IReadOnlyDictionary<string, double> Snapshot()
    {
        lock (Gate)
        {
            if (_accountKey.Length == 0)
            {
                return new Dictionary<string, double>(StringComparer.Ordinal);
            }

            return new Dictionary<string, double>(LoadLocked().Days, StringComparer.Ordinal);
        }
    }

    private static UsageLog LoadLocked()
    {
        if (_loaded)
        {
            return _log ??= new UsageLog();
        }

        _loaded = true;
        TryRemoveLegacyPlaintext();

        if (_accountKey.Length == 0)
        {
            return _log ??= new UsageLog();
        }

        string path = FilePathFor(_accountKey);
        try
        {
            if (!File.Exists(path))
            {
                // 分账之前只有一本账：第一次给账号建账时接过来，接完旧文件就删
                TryAdoptLegacyLocked();
                return _log ??= new UsageLog();
            }

            byte[] sealedBytes = File.ReadAllBytes(path);
            if (!TryUnprotect(sealedBytes, out byte[] plain))
            {
                RecordRejected = true;   // 解密/完整性校验没过：文件被改过，或不是这台机器这个用户封的
                return _log ??= new UsageLog();
            }

            UsageLog? loaded = JsonSerializer.Deserialize(
                Encoding.UTF8.GetString(plain), UsageJsonContext.Default.UsageLog);
            if (loaded is null
                || loaded.Version < CurrentVersion
                || !string.Equals(loaded.Account, _accountKey, StringComparison.Ordinal))
            {
                RecordRejected = true;   // 解开了但不是这个号的本子（被对调/改过）
                return _log ??= new UsageLog();
            }

            loaded.Days ??= [];
            _log = loaded;
        }
        catch
        {
            // 读不出来（IO/权限这类）就当从今天开始，别让热力图把主页带崩
        }

        return _log ??= new UsageLog();
    }

    private static bool SaveLocked(UsageLog log)
    {
        if (_accountKey.Length == 0)
        {
            return false;
        }

        string path = FilePathFor(_accountKey);
        string temp = path + ".tmp";
        log.Account = _accountKey;
        try
        {
            Directory.CreateDirectory(FolderPath);
            string text = JsonSerializer.Serialize(log, UsageJsonContext.Default.UsageLog);
            byte[] sealedBytes = Protect(Encoding.UTF8.GetBytes(text));

            // 先写临时文件再原子替换：写到一半掉电也不会留下一个解不开的半截账本
            File.WriteAllBytes(temp, sealedBytes);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch
        {
            // 记录失败不影响播放；下一次到点再写
            try
            {
                File.Delete(temp);
            }
            catch
            {
                // 临时文件清不掉也不影响主账本
            }

            return false;
        }
    }

    /// <summary>分账前的单本账本：只有当前账号还没有自己的文件时才接一次，接完删除旧文件。</summary>
    private static bool TryAdoptLegacyLocked()
    {
        try
        {
            if (!File.Exists(LegacyLedgerPath))
            {
                return false;
            }

            byte[] sealedBytes = File.ReadAllBytes(LegacyLedgerPath);
            if (!TryUnprotect(sealedBytes, out byte[] plain))
            {
                return false;
            }

            UsageLog? legacy = JsonSerializer.Deserialize(
                Encoding.UTF8.GetString(plain), UsageJsonContext.Default.UsageLog);
            if (legacy is null
                || legacy.Version < CurrentVersion
                || !string.IsNullOrEmpty(legacy.Account))
            {
                return false;
            }

            legacy.Account = _accountKey;
            legacy.Days ??= [];
            if (!SaveLocked(legacy))
            {
                return false;   // 新本子没落成，旧本子先留着，下次再试
            }

            _log = legacy;
            File.Delete(LegacyLedgerPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string FilePathFor(string accountKey) =>
        Path.Combine(FolderPath, "usage." + accountKey + ".dat");

    /// <summary>文件名只放 uid 的哈希：不把账号 ID 明晃晃摊在目录里，也足够避免两个号撞名。</summary>
    private static string KeyOf(string uid) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uid)))[..16];

    private static void PruneLocked(UsageLog log)
    {
        string cutoff = DateTime.Now.AddDays(-RetainDays).ToString("yyyy-MM-dd");
        List<string> stale = [];
        foreach (string key in log.Days.Keys)
        {
            if (string.CompareOrdinal(key, cutoff) < 0)
            {
                stale.Add(key);
            }
        }

        foreach (string key in stale)
        {
            log.Days.Remove(key);
        }
    }

    /// <summary>旧版明文账本留在盘上只会把“可随手改的旧数据”混进来：升级后清掉，不导入。</summary>
    private static void TryRemoveLegacyPlaintext()
    {
        try
        {
            if (File.Exists(LegacyPlainPath))
            {
                File.Delete(LegacyPlainPath);
            }
        }
        catch
        {
            // 删不掉也不读它
        }
    }

    // ===== DPAPI：加解密都在进程内同步做，账本只有几 KB，不占 UI =====

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr dataDescr,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private static byte[] Protect(byte[] plain)
    {
        IntPtr plainPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        DataBlob output = default;
        try
        {
            plainPtr = CopyToNative(plain);
            entropyPtr = CopyToNative(Entropy);
            var input = new DataBlob { Size = plain.Length, Data = plainPtr };
            var entropy = new DataBlob { Size = Entropy.Length, Data = entropyPtr };

            if (!CryptProtectData(ref input, "WinDouYin usage ledger", ref entropy,
                    IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return CopyFromNative(output);
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                LocalFree(output.Data);
            }

            if (plainPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(plainPtr);
            }

            if (entropyPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(entropyPtr);
            }
        }
    }

    private static bool TryUnprotect(byte[] sealedBytes, out byte[] plain)
    {
        plain = [];
        IntPtr sealedPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        DataBlob output = default;
        try
        {
            sealedPtr = CopyToNative(sealedBytes);
            entropyPtr = CopyToNative(Entropy);
            var input = new DataBlob { Size = sealedBytes.Length, Data = sealedPtr };
            var entropy = new DataBlob { Size = Entropy.Length, Data = entropyPtr };

            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropy,
                    IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
            {
                return false;
            }

            plain = CopyFromNative(output);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                LocalFree(output.Data);
            }

            if (sealedPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(sealedPtr);
            }

            if (entropyPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(entropyPtr);
            }
        }
    }

    private static IntPtr CopyToNative(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    private static byte[] CopyFromNative(DataBlob blob)
    {
        byte[] bytes = new byte[blob.Size];
        Marshal.Copy(blob.Data, bytes, 0, blob.Size);
        return bytes;
    }
}

[JsonSerializable(typeof(UsageStore.UsageLog))]
internal sealed partial class UsageJsonContext : JsonSerializerContext
{
}
