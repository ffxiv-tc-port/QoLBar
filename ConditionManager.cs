using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace QoLBar;

public interface IDisplayPriority
{
    public int DisplayPriority { get; }
}

public interface ICondition : IDisplayPriority
{
    public string ID { get; }
    public string ConditionName { get; }
    public bool Check(dynamic arg);
}

public interface IDrawableCondition
{
    public string GetTooltip(CndCfg cndCfg);
    public string GetSelectableTooltip(CndCfg cndCfg);
    public void Draw(CndCfg cndCfg);
}

public interface IArgCondition
{
    public dynamic GetDefaultArg(CndCfg cndCfg);
}

public interface IOnImportCondition
{
    public void OnImport(CndCfg cndCfg);
}

public interface IConditionCategory : IDisplayPriority
{
    public string CategoryName { get; }
}

public interface IConditionSetPreset
{
    public string Name { get; }
    public CndSetCfg Generate();
}

/// <summary>條件組評估結果的不可變快照：framework 執行緒每幀發布，任何執行緒都可以讀。</summary>
/// <remarks>
/// 🔴 IPC 端點跑在呼叫端插件的執行緒上，不可直接呼叫 <see cref="ConditionManager.CheckConditionSet(int)"/>：
/// 那會寫 framework 執行緒同時在改的四個裸容器、在呼叫端執行緒做原生讀取（AVE 攔不到）、走訪會被增刪的
/// <c>QoLBar.Config.CndSetCfgs</c>。快照只複製已算好的結果；唯一主動求值的是 IPC 預熱（在 framework 執行緒上）。
/// </remarks>
public sealed class ConditionSetSnapshot
{
    /// <summary>該格條件組從來沒被評估過（沒有人參照它，也沒在設定視窗打開過）。</summary>
    public const byte Unknown = 0;
    public const byte KnownFalse = 1;
    public const byte KnownTrue = 2;

    public static readonly ConditionSetSnapshot Empty = new(Array.Empty<byte>(), Array.Empty<string>());

    // 🔴 這兩個陣列建構之後絕不再寫入 —— 「不可變」是靠紀律，不是靠型別。
    private readonly byte[] states;
    private readonly string[] names;

    public ConditionSetSnapshot(byte[] states, string[] names)
    {
        this.states = states;
        this.names = names;
    }

    public int Count => states.Length;

    /// <summary>取第 <paramref name="i"/> 組的評估結果；沒有評估過或索引越界就回 <see langword="false"/>。</summary>
    public bool TryGet(int i, out bool value)
    {
        value = false;
        if (i < 0 || i >= states.Length) return false;
        var s = states[i];
        if (s == Unknown) return false;
        value = s == KnownTrue;
        return true;
    }

    /// <summary>條件組名稱的副本（給 IPC 端點回答用，呼叫端拿到的是自己的一份）。</summary>
    public string[] CopyNames() => (string[])names.Clone();

    /// <summary>內容是否與 framework 執行緒剛算好的暫存區完全相同（相同就不必換一份新的）。</summary>
    public bool Matches(byte[] otherStates, string[] otherNames)
    {
        if (states.Length != otherStates.Length || names.Length != otherNames.Length) return false;
        for (var i = 0; i < states.Length; i++)
            if (states[i] != otherStates[i]) return false;
        for (var i = 0; i < names.Length; i++)
            if (!string.Equals(names[i], otherNames[i], StringComparison.Ordinal)) return false;
        return true;
    }
}

public static class ConditionManager
{
    public enum BinaryOperator
    {
        AND,
        OR,
        EQUALS,
        XOR
    }

    private static readonly Dictionary<string, ICondition> conditions = new();
    private static readonly Dictionary<ICondition, IConditionCategory> categoryMap = new();
    private static readonly Dictionary<(ICondition, dynamic), bool> conditionCache = new();
    private static readonly Dictionary<CndSetCfg, (bool prev, float time)> conditionSetCache = new();
    private static readonly Dictionary<CndSetCfg, List<bool>> debugSteps = new();
    private static readonly HashSet<CndSetCfg> lockedSets = new();
    private static float lastConditionCache = 0;

    #region 給 IPC 端點讀的快照（framework 執行緒發布）

    // 🔴 下面這兩個暫存區只有 framework 執行緒碰（PublishSnapshot 內），不對外曝光。
    private static byte[] snapshotStates = Array.Empty<byte>();
    private static string[] snapshotNames = Array.Empty<string>();

    // 已發布的快照。寫入只在 framework 執行緒、讀取可能在任何執行緒 ⇒ 走 Volatile。
    private static ConditionSetSnapshot publishedSnapshot = ConditionSetSnapshot.Empty;

    private const long SnapshotMissLogIntervalMs = 10_000;
    private static long lastSnapshotMissLog = -1;

    // 「最近有人透過 IPC 問過第 i 組」→ 上次被問的 Environment.TickCount64。
    // 🔴 寫入端是 IPC 呼叫端的執行緒、讀取與清除端是 framework 執行緒 ⇒ 必須是 ConcurrentDictionary。
    // 上限只是防呆（檢查與寫入不是原子的，筆數可能短暫略超，無害）。
    private static readonly ConcurrentDictionary<int, long> ipcWarmRequests = new();
    private const long IpcWarmTtlMs = 5_000;
    private const int MaxIpcWarmEntries = 64;

    // 快照裡的一格若比這個秒數更舊就當成 Unknown，擋的是預熱停止後凍住的舊答案。
    // 🔑 必須遠大於 CheckConditionSet 的 0.1 秒求值 TTL：被列參照的條件組每 0.1 秒至少更新一次。
    private const float SnapshotStaleSeconds = 1.0f;

    // 上一次清理時看到的條件組數量（見 PruneConditionSetCaches）。
    private static int lastPrunedSetCount = -1;

    /// <summary>目前已發布的快照。<b>任何執行緒都可以讀。</b></summary>
    public static ConditionSetSnapshot Snapshot => Volatile.Read(ref publishedSnapshot);

    /// <summary>framework 執行緒每幀在 <see cref="UpdateCache"/> 之後呼叫，把這一幀已算好的結果與名稱發布成快照。</summary>
    /// <remarks>
    /// 🔴 刻意只複製 <c>conditionSetCache</c> 裡現成的值、除預熱外不主動評估：否則沒有列參照的條件組也要每幀跑
    /// <c>ICondition.Check</c>（原生讀取），並改變既有求值時機。代價是沒評估過的組在快照裡是 Unknown（IPC 回 false）。
    /// 內容沒變就不換物件（常見情況零配置）。
    /// </remarks>
    public static void PublishSnapshot()
    {
        var sets = QoLBar.Config.CndSetCfgs;
        var n = sets.Count;

        // 🔑 刻意不每幀走訪：數量變了，或快取筆數多於條件組數（刪一個又加一個、Reload 換掉整份設定）才清。
        if (n != lastPrunedSetCount || conditionSetCache.Count > n)
        {
            lastPrunedSetCount = n;
            PruneConditionSetCaches(sets);
        }

        // 預熱的結果落進 conditionSetCache，下面建快照時就抄得到。
        WarmIpcRequestedSets(sets, n);

        if (snapshotStates.Length != n)
        {
            snapshotStates = new byte[n];
            snapshotNames = new string[n];
        }

        var now = QoLBar.RunTime;
        for (var i = 0; i < n; i++)
        {
            var set = sets[i];
            snapshotNames[i] = set.Name;
            snapshotStates[i] = conditionSetCache.TryGetValue(set, out var c) && now - c.time <= SnapshotStaleSeconds
                ? (c.prev ? ConditionSetSnapshot.KnownTrue : ConditionSetSnapshot.KnownFalse)
                : ConditionSetSnapshot.Unknown;
        }

        var current = Volatile.Read(ref publishedSnapshot);
        if (current.Matches(snapshotStates, snapshotNames)) return;

        Volatile.Write(ref publishedSnapshot,
            new ConditionSetSnapshot((byte[])snapshotStates.Clone(), (string[])snapshotNames.Clone()));
    }

    /// <summary>把 <c>conditionSetCache</c>／<c>debugSteps</c> 裡「已經不在設定裡」的條件組清掉。</summary>
    /// <remarks>
    /// 兩張表的鍵是 <see cref="CndSetCfg"/> 的參考，而 <see cref="UpdateCache"/> 只清 <c>conditionCache</c>：
    /// 不清的話刪掉的條件組會永遠留著。只在條件組集合變動時呼叫（不是每幀成本）。
    /// <c>lockedSets</c> 刻意不清：它只在 <see cref="CheckConditionSet(CndSetCfg)"/> 執行期間有內容、進出成對，動它會破壞循環偵測。
    /// </remarks>
    private static void PruneConditionSetCaches(List<CndSetCfg> sets)
    {
        if (conditionSetCache.Count == 0 && debugSteps.Count == 0) return;

        var live = new HashSet<CndSetCfg>(sets);

        foreach (var key in conditionSetCache.Keys.ToList())
            if (!live.Contains(key))
                conditionSetCache.Remove(key);

        foreach (var key in debugSteps.Keys.ToList())
            if (!live.Contains(key))
                debugSteps.Remove(key);
    }

    /// <summary>在 framework 執行緒上評估最近 <see cref="IpcWarmTtlMs"/> 毫秒內被 IPC 問過的條件組。</summary>
    /// <remarks>
    /// 讓只有別的插件在問的條件組也拿得到真答案：第一次查詢 miss 並登記，下一幀算出，之後就是真答案。
    /// 🔴 求值刻意放在這條執行緒（<c>ICondition.Check</c> 有原生指標解參）。不另設每幀上限：鍵最多
    /// <see cref="MaxIpcWarmEntries"/> 個且逾時即清，被列參照的組在 0.1 秒 TTL 內只是一次字典命中。
    /// </remarks>
    private static void WarmIpcRequestedSets(List<CndSetCfg> sets, int n)
    {
        if (ipcWarmRequests.IsEmpty) return;

        var now = Environment.TickCount64;
        foreach (var kv in ipcWarmRequests)
        {
            if (now - kv.Value >= IpcWarmTtlMs)
            {
                ipcWarmRequests.TryRemove(kv.Key, out _);
                continue;
            }

            var i = kv.Key;
            if (i >= n) continue;

            CheckConditionSet(sets[i]);
        }
    }

    /// <summary>IPC 端點 <c>QoLBar.CheckConditionSet</c> 的實作。<b>跑在呼叫端外掛的執行緒上。</b></summary>
    /// <remarks>
    /// 🔴 只讀快照：不評估、不寫共用容器、不碰 <c>QoLBar.Config.CndSetCfgs</c>、不呼叫 <c>ICondition.Check</c>。
    /// 快照裡沒有這一組時回 <see langword="false"/>（與索引不存在同值）並寫節流過的 Information；登記預熱後下一幀起是真答案。
    /// </remarks>
    public static bool CheckConditionSetForIpc(int i)
    {
        // 只登記，求值交給下一幀的 WarmIpcRequestedSets。
        RegisterIpcWarmRequest(i);

        var snapshot = Snapshot;
        if (snapshot.TryGet(i, out var value)) return value;

        LogSnapshotMiss(i, snapshot.Count);
        return false;
    }

    // 跑在 IPC 呼叫端的執行緒上。只碰 ConcurrentDictionary，不碰任何裸容器、不求值。
    private static void RegisterIpcWarmRequest(int i)
    {
        if (i < 0) return;
        if (ipcWarmRequests.Count >= MaxIpcWarmEntries && !ipcWarmRequests.ContainsKey(i)) return;
        ipcWarmRequests[i] = Environment.TickCount64;
    }

    /// <summary>IPC 端點 <c>QoLBar.GetConditionSets</c> 的實作。<b>跑在呼叫端外掛的執行緒上。</b></summary>
    /// <remarks>🔴 不直接走訪 <c>QoLBar.Config.CndSetCfgs</c>（framework 執行緒正在增刪），從同一份快照回答。</remarks>
    public static string[] GetConditionSetNamesForIpc() => Snapshot.CopyNames();

    // 跑在呼叫端執行緒，所以用 CAS 節流：第一次一定放行，之後每 10 秒最多一則。
    private static void LogSnapshotMiss(int i, int count)
    {
        var now = Environment.TickCount64;
        var last = Volatile.Read(ref lastSnapshotMissLog);
        if (last >= 0 && now - last < SnapshotMissLogIntervalMs) return;
        if (Interlocked.CompareExchange(ref lastSnapshotMissLog, now, last) != last) return;

        DalamudApi.LogInfo($"[QoL Bar] IPC CheckConditionSet({i}) answered false from the published snapshot "
                           + $"(snapshot has {count} set(s), but no evaluated result for that index). "
                           + "A condition set that no bar references is never evaluated, so it stays unknown. "
                           + "Please report this if you expected a real answer.");
    }

    #endregion

    public static List<(IConditionCategory category, List<ICondition> conditions)> ConditionCategories { get; private set; } = new();
    public static List<IConditionSetPreset> Presets { get; } = new();

    public static void Initialize()
    {
        foreach (var t in Assembly.GetExecutingAssembly().GetTypes().Where(t => t.IsAssignableTo(typeof(IConditionCategory)) && !t.IsInterface))
        {
            var category = (IConditionCategory)Activator.CreateInstance(t);
            if (category == null) continue;

            var list = new List<ICondition>();
            ConditionCategories.Add((category, list));
            if (!t.IsAssignableTo(typeof(ICondition))) continue;

            list.Add((ICondition)category);
        }

        foreach (var t in Assembly.GetExecutingAssembly().GetTypes().Where(t => t.IsAssignableTo(typeof(ICondition)) && !t.IsInterface))
        {
            var condition = (ICondition)Activator.CreateInstance(t);
            if (condition == null) continue;

            conditions.Add(condition.ID, condition);

            var categoryType = t.GetCustomAttributes().FirstOrDefault(attr => attr.GetType().IsAssignableTo(typeof(IConditionCategory)))?.GetType();
            if (categoryType == null)
            {
                if (t.IsAssignableTo(typeof(IConditionCategory)))
                    categoryMap.Add(condition, (IConditionCategory)condition);
                continue;
            }

            var (category, list) = ConditionCategories.FirstOrDefault(tuple => tuple.category.GetType() == categoryType);
            if (category == null) continue;

            list.Add(condition);
            categoryMap.Add(condition, category);
        }

        ConditionCategories = ConditionCategories.OrderBy(t => t.category.DisplayPriority).ToList();
        for (int i = 0; i < ConditionCategories.Count; i++)
        {
            var (category, list) = ConditionCategories[i];
            ConditionCategories[i] = (category, list.OrderBy(c => c.DisplayPriority).ToList());
        }

        foreach (var t in Assembly.GetExecutingAssembly().GetTypes().Where(t => t.IsAssignableTo(typeof(IConditionSetPreset)) && !t.IsInterface))
        {
            var preset = (IConditionSetPreset)Activator.CreateInstance(t);
            if (preset == null) continue;
            Presets.Add(preset);
        }
    }

    /// <summary>條件表建好了沒（<see cref="Initialize"/> 之前，任何 ID 都查不到）。</summary>
    public static bool IsReady => conditions.Count > 0;

    public static ICondition GetCondition(string id) => conditions.TryGetValue(id, out var condition) ? condition : null;

    /// <summary>條件為 null 或沒有分類時回 null。</summary>
    public static IConditionCategory GetConditionCategory(ICondition condition) => condition != null && categoryMap.TryGetValue(condition, out var category) ? category : null;

    public static IConditionCategory GetConditionCategory(string id) => GetConditionCategory(GetCondition(id));

    public static bool CheckCondition(string id, dynamic arg = null, bool negate = false)
    {
        var condition = GetCondition(id);
        return condition != null && (!negate ? CheckCondition(condition, arg, null) : !CheckCondition(condition, arg, null));
    }

    private static bool CheckCondition(ICondition condition, dynamic arg, string setName)
    {
        if (conditionCache.TryGetValue((condition, arg), out bool cache)) // ReSharper / Rider hates this being a var for some reason
            return cache;

        try
        {
            cache = condition.Check(arg);
        }
        catch (Exception e)
        {
            // 條件擲例外時算成 false，並留下一條可回報的線索（不然完全查不到原因）。
            LogConditionError(condition, setName, e);
            cache = false;
        }

        conditionCache[(condition, arg)] = cache;
        return cache;
    }

    private static bool CheckUnaryCondition(bool negate, ICondition condition, dynamic arg, string setName)
    {
        try
        {
            return !negate ? condition.Check(arg) : !condition.Check(arg);
        }
        catch (Exception e)
        {
            // 條件擲例外時算成 false，並留下一條可回報的線索。
            LogConditionError(condition, setName, e);
            return false;
        }
    }

    private static bool CheckBinaryCondition(bool prev, BinaryOperator op, bool negate, ICondition condition, dynamic arg, string setName)
    {
        return op switch
        {
            BinaryOperator.AND => prev && CheckUnaryCondition(negate, condition, arg, setName),
            BinaryOperator.OR => prev || CheckUnaryCondition(negate, condition, arg, setName),
            BinaryOperator.EQUALS => prev == CheckUnaryCondition(negate, condition, arg, setName),
            BinaryOperator.XOR => prev ^ CheckUnaryCondition(negate, condition, arg, setName),
            _ => prev
        };
    }

    public static bool CheckConditionSet(int i) => i >= 0 && i < QoLBar.Config.CndSetCfgs.Count && CheckConditionSet(QoLBar.Config.CndSetCfgs[i]);

    public static bool CheckConditionSet(CndSetCfg set)
    {
        if (lockedSets.Contains(set))
            return conditionSetCache.TryGetValue(set, out var c) && c.prev;

        if (conditionSetCache.TryGetValue(set, out var cache) && QoLBar.RunTime <= cache.time + (QoLBar.Config.NoConditionCache ? 0 : 0.1f))
            return cache.prev;

        lockedSets.Add(set);

        var first = true;
        var prev = true;
        var steps = new List<bool>();
        foreach (var cnd in set.Conditions)
        {
            var condition = GetCondition(cnd.ID);
            if (condition == null) continue;

            if (first)
            {
                prev = CheckUnaryCondition(cnd.Negate, condition, cnd.Arg, set.Name);
                first = false;
            }
            else
            {
                prev = CheckBinaryCondition(prev, cnd.Operator, cnd.Negate, condition, cnd.Arg, set.Name);
            }

            steps.Add(prev);
        }

        lockedSets.Remove(set);

        conditionSetCache[set] = (prev, QoLBar.RunTime);
        debugSteps[set] = steps;
        return prev;
    }

    #region 條件擲例外時的節流診斷

    // 條件擲例外（例如 CS Instance() 位址沒解到）一律算 false，這裡只多寫一則 log，回傳值與快取不變。

    // 鍵＝(條件型別 ID, 條件組名)。上限只是防呆（使用者反覆改名可能長出新鍵），滿了就整個清掉。
    private static readonly Dictionary<(string conditionId, string setName), long> lastConditionErrorLog = new();
    private static readonly object conditionErrorLogLock = new();
    private const long ConditionErrorLogIntervalMs = 60_000;
    private const int MaxConditionErrorLogKeys = 256;

    /// <summary>條件擲例外時寫一則節流過的 Information；log 呼叫在鎖外面。</summary>
    private static void LogConditionError(ICondition condition, string setName, Exception e)
    {
        if (!ShouldLogConditionError(condition.ID, setName)) return;

        DalamudApi.LogInfo($"[QoL Bar] Condition '{condition.ID}' in condition set '{setName ?? "(none)"}' threw "
                           + $"{e.GetType().Name}: {e.Message} — it is being evaluated as false. "
                           + "Please report this if a condition set is not behaving as expected.");
    }

    // 鎖內絕不做 I/O：只比時間、記時間、回一個 bool。
    private static bool ShouldLogConditionError(string conditionId, string setName)
    {
        var now = Environment.TickCount64;
        var key = (conditionId, setName ?? string.Empty);

        lock (conditionErrorLogLock)
        {
            if (lastConditionErrorLog.TryGetValue(key, out var last) && now - last < ConditionErrorLogIntervalMs)
                return false;

            if (lastConditionErrorLog.Count >= MaxConditionErrorLogKeys && !lastConditionErrorLog.ContainsKey(key))
                lastConditionErrorLog.Clear();

            lastConditionErrorLog[key] = now;
            return true;
        }
    }

    #endregion

    public static List<bool> GetDebugSteps(CndSetCfg set) => debugSteps.TryGetValue(set, out var steps) ? steps : null;

    public static void UpdateCache()
    {
        if (QoLBar.Config.NoConditionCache)
        {
            conditionCache.Clear();
            return;
        }

        if (QoLBar.RunTime < lastConditionCache + 0.1f) return;

        conditionCache.Clear();
        lastConditionCache = QoLBar.RunTime;
    }

    public static void SwapConditionSet(int from, int to)
    {
        var set = QoLBar.Config.CndSetCfgs[from];

        foreach (var bar in QoLBar.Config.BarCfgs)
        {
            if (bar.ConditionSet == from)
                bar.ConditionSet = to;
            else if (bar.ConditionSet == to)
                bar.ConditionSet = from;
        }

        foreach (var condition in from s in QoLBar.Config.CndSetCfgs from condition in s.Conditions where condition.ID == Conditions.ConditionSetCondition.constID select condition)
        {
            if (condition.Arg == from)
                condition.Arg = to;
            else if (condition.Arg == to)
                condition.Arg = from;
        }

        QoLBar.Config.CndSetCfgs.RemoveAt(from);
        QoLBar.Config.CndSetCfgs.Insert(to, set);
        QoLBar.Config.Save();

        // 訂閱端擲例外會直接丟回這裡（在設定視窗的 Draw 裡），所以自己接住。
        try { IPC.MovedConditionSetProvider.SendMessage(from, to); }
        catch (Exception e) { DalamudApi.LogError("[IPC] QoLBar.MovedConditionSet subscriber failed", e); }
    }

    public static void RemoveConditionSet(int i)
    {
        foreach (var bar in QoLBar.Config.BarCfgs)
        {
            if (bar.ConditionSet > i)
                bar.ConditionSet -= 1;
            else if (bar.ConditionSet == i)
                bar.ConditionSet = -1;
        }

        foreach (var s in QoLBar.Config.CndSetCfgs)
        {
            for (int j = s.Conditions.Count - 1; j >= 0; j--)
            {
                var cond = s.Conditions[j];
                if (cond.ID != Conditions.ConditionSetCondition.constID) continue;

                if (cond.Arg > i)
                    cond.Arg -= 1;
                else if (cond.Arg == i)
                    s.Conditions.RemoveAt(j);
            }
        }

        QoLBar.Config.CndSetCfgs.RemoveAt(i);
        QoLBar.Config.Save();

        try { IPC.RemovedConditionSetProvider.SendMessage(i); }
        catch (Exception e) { DalamudApi.LogError("[IPC] QoLBar.RemovedConditionSet subscriber failed", e); }
    }

    public static void ShiftCondition(CndSetCfg set, CndCfg cndCfg, bool increment)
    {
        var i = set.Conditions.IndexOf(cndCfg);
        if (!increment ? i <= 0 : i >= (set.Conditions.Count - 1)) return;

        var j = (increment ? i + 1 : i - 1);
        var condition = set.Conditions[i];
        set.Conditions.RemoveAt(i);
        set.Conditions.Insert(j, condition);
        QoLBar.Config.Save();
    }
}