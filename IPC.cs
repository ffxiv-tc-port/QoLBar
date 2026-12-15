using System;
using System.Collections.Concurrent;
using Dalamud.Plugin.Ipc;

namespace QoLBar;

public static class IPC
{
    public const int IPCVersion = 1;
    public static readonly ICallGateProvider<object> InitializedProvider = DalamudApi.PluginInterface.GetIpcProvider<object>("QoLBar.Initialized");
    public static readonly ICallGateProvider<object> DisposedProvider = DalamudApi.PluginInterface.GetIpcProvider<object>("QoLBar.Disposed");
    public static readonly ICallGateProvider<string> GetVersionProvider = DalamudApi.PluginInterface.GetIpcProvider<string>("QoLBar.GetVersion");
    public static readonly ICallGateProvider<int> GetIPCVersionProvider = DalamudApi.PluginInterface.GetIpcProvider<int>("QoLBar.GetIPCVersion");
    public static readonly ICallGateProvider<string, object> ImportBarProvider = DalamudApi.PluginInterface.GetIpcProvider<string, object>("QoLBar.ImportBar");
    public static readonly ICallGateProvider<string[]> GetConditionSetsProvider = DalamudApi.PluginInterface.GetIpcProvider<string[]>("QoLBar.GetConditionSets");
    public static readonly ICallGateProvider<int, bool> CheckConditionSetProvider = DalamudApi.PluginInterface.GetIpcProvider<int, bool>("QoLBar.CheckConditionSet");
    public static readonly ICallGateProvider<int, int, object> MovedConditionSetProvider = DalamudApi.PluginInterface.GetIpcProvider<int, int, object>("QoLBar.MovedConditionSet");
    public static readonly ICallGateProvider<int, object> RemovedConditionSetProvider = DalamudApi.PluginInterface.GetIpcProvider<int, object>("QoLBar.RemovedConditionSet");

    public static void Initialize()
    {
        GetVersionProvider.RegisterFunc(() => QoLBar.Config.PluginVersion);
        GetIPCVersionProvider.RegisterFunc(() => IPCVersion);
        ImportBarProvider.RegisterAction(QueueImport);
        // 🔴 這兩個端點跑在呼叫端外掛的執行緒上，所以一律只讀 framework 執行緒每幀發布的
        // 不可變快照 —— 不走訪 Config.CndSetCfgs（framework 執行緒會增刪它），
        // 也不呼叫 ConditionManager.CheckConditionSet（那會寫四個裸字典，並在呼叫端的
        // 執行緒上執行帶原生記憶體讀取的 ICondition.Check）。詳見 ConditionSetSnapshot。
        GetConditionSetsProvider.RegisterFunc(ConditionManager.GetConditionSetNamesForIpc);
        CheckConditionSetProvider.RegisterFunc(ConditionManager.CheckConditionSetForIpc);
    }

    // ImportBar 跑在呼叫端的執行緒上：這裡只排隊，由 framework 執行緒在 Update 取出匯入（會改列清單、存檔）。
    private static readonly ConcurrentQueue<string> pendingImports = new();
    private const int MaxPendingImports = 16;

    private static void QueueImport(string import)
    {
        if (string.IsNullOrEmpty(import)) return;
        if (pendingImports.Count >= MaxPendingImports)
        {
            DalamudApi.LogWarning($"[IPC] QoLBar.ImportBar ignored: {MaxPendingImports} imports are already waiting.");
            return;
        }
        pendingImports.Enqueue(import);
    }

    /// <summary>framework 執行緒每幀呼叫。</summary>
    public static void DrainPendingImports(PluginUI ui)
    {
        while (pendingImports.TryDequeue(out var import))
        {
            try { ui.ImportBar(import); }
            catch (Exception e) { DalamudApi.LogError("[IPC] QoLBar.ImportBar failed", e); }
        }
    }

    public static void Dispose()
    {
        GetVersionProvider.UnregisterFunc();
        GetIPCVersionProvider.UnregisterFunc();
        ImportBarProvider.UnregisterAction();
        GetConditionSetsProvider.UnregisterFunc();
        CheckConditionSetProvider.UnregisterFunc();
    }
}
