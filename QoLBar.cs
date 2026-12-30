using System;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Linq.Expressions;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;

// Disclaimer: I have no idea what I'm doing.
namespace QoLBar;

public class QoLBar : IDalamudPlugin
{
    public static QoLBar Plugin { get; private set; }
    public static Configuration Config { get; private set; }

    public PluginUI ui;
    private bool pluginReady = false;

    public static TextureDictionary TextureDictionary => Config.UseHRIcons ? textureDictionaryHR : textureDictionaryLR;
    public static readonly TextureDictionary textureDictionaryLR = new(false, false);
    public static readonly TextureDictionary textureDictionaryHR = new(true, false);
    public static readonly TextureDictionary textureDictionaryGSLR = new(false, true);
    public static readonly TextureDictionary textureDictionaryGSHR = new(true, true);

    public const float DefaultFontSize = 17;
    public const float MaxFontSize = 64;
    public static IFontHandle Font { get; private set; }

    public QoLBar(IDalamudPluginInterface pluginInterface)
    {
        Plugin = this;
        Localization.Init(pluginInterface.AssemblyLocation.DirectoryName);
        DalamudApi.Initialize(this, pluginInterface);

        Config = (Configuration)DalamudApi.PluginInterface.GetPluginConfig() ?? new();
        Config.Initialize();
        Config.TryBackup(); // Backup on version change

        DalamudApi.Framework.Update += Update;

        ui = new PluginUI();
        DalamudApi.PluginInterface.UiBuilder.OpenConfigUi += ToggleConfig;
        DalamudApi.PluginInterface.UiBuilder.Draw += Draw;
        SetupFont();

        CheckHideOptOuts();

        ReadyPlugin();
    }

    public void ReadyPlugin()
    {
        try
        {
            IPC.Initialize();

            var iconPath = Config.GetPluginIconPath();
            textureDictionaryLR.AddUserIcons(iconPath);
            textureDictionaryHR.AddUserIcons(iconPath);

            TextureDictionary.AddExtraTextures(textureDictionaryLR, textureDictionaryHR);
            TextureDictionary.AddExtraTextures(textureDictionaryGSLR, textureDictionaryGSHR);
            IconBrowserUI.BuildCache(false);

            Game.Initialize();
            ConditionManager.Initialize();

            pluginReady = true;
            IPC.InitializedProvider.SendMessage();
        }
        catch (Exception e)
        {
            DalamudApi.LogError($"Failed loading QoLBar!\n{e}");
        }
    }

    public void Reload()
    {
        // 讀好、整理好才換上去：任何一步擲例外，目前的設定原封不動。
        var config = (Configuration)DalamudApi.PluginInterface.GetPluginConfig() ?? throw new InvalidOperationException("The config file is empty.");
        config.Initialize();
        Config = config;
        Config.UpdateVersion();
        Config.Save();
        ui.Reload();
        CheckHideOptOuts();
    }

    public void ToggleConfig() => ui.ToggleConfig();

    [Command("/qolbar")]
    [HelpMessage("Open the configuration menu.")]
    public void ToggleConfig(string command, string argument) => ToggleConfig();

    [Command("/qolicons")]
    [HelpMessage("Open the icon browser.")]
    public void ToggleIconBrowser(string command = null, string argument = null) => IconBrowserUI.ToggleIconBrowser();

    [Command("/qolvisible")]
    [HelpMessage("Hide or reveal a bar using its name or index. Usage: /qolvisible [on|off|toggle] <bar>")]
    private void OnQoLVisible(string command, string argument)
    {
        var reg = Regex.Match(argument, @"^(\w+) (.+)");
        if (reg.Success)
        {
            var subcommand = reg.Groups[1].Value.ToLower();
            var bar = reg.Groups[2].Value;
            var useID = int.TryParse(bar, out var id);
            switch (subcommand)
            {
                case "on":
                case "reveal":
                case "r":
                    if (useID)
                        ui.SetBarHidden(id - 1, false, false);
                    else
                        ui.SetBarHidden(bar, false, false);
                    break;
                case "off":
                case "hide":
                case "h":
                    if (useID)
                        ui.SetBarHidden(id - 1, false, true);
                    else
                        ui.SetBarHidden(bar, false, true);
                    break;
                case "toggle":
                case "t":
                    if (useID)
                        ui.SetBarHidden(id - 1, true);
                    else
                        ui.SetBarHidden(bar, true);
                    break;
                default:
                    PrintError("Invalid subcommand.".Loc());
                    break;
            }
        }
        else
            PrintError("Usage: /qolvisible [on|off|toggle] <bar>".Loc());
    }

    [Command("/performance")]
    [HelpMessage("Starts playing an instrument.")]
    public void OnPerformance(string command, string argument)
    {
        if (!byte.TryParse(argument, out var b)
            && DalamudApi.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Perform>().FirstOrDefault(r
                => argument?.Equals(r.Instrument.ExtractText(), StringComparison.CurrentCultureIgnoreCase) ?? false) is { RowId: > 0 } r)
            b = (byte)r.RowId;

        if (b == 0)
            PrintError("Invalid instrument.".Loc());
        else
            Game.StartPerformance(b);
    }

    public static bool HasPlugin(string name) => DalamudApi.PluginInterface.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName == name);

    public static bool IsLoggedIn() => ConditionManager.CheckCondition("l");

    public static float RunTime => (float)DalamudApi.PluginInterface.LoadTimeDelta.TotalSeconds;
    public static long FrameCount => (long)DalamudApi.PluginInterface.UiBuilder.FrameCount;
    private void Update(IFramework framework)
    {
        if (!pluginReady) return;

        Config.DoTimedBackup();
        IPC.DrainPendingImports(ui);
        Game.ReadyCommand();
        Game.ShowPendingNotices();
        Keybind.Run();
        Keybind.SetupHotkeys(ui.bars);
        ConditionManager.UpdateCache();

        // 給 IPC 端點讀的快照；刻意放在 UpdateCache() 之後。
        ConditionManager.PublishSnapshot();
    }

    private void Draw()
    {
        // 刻意在 pluginReady 早退之前：別的插件在就緒前就可能呼叫 IPC，要讀這份 ImGui 狀態快取。
        ImGuiEx.UpdateFrameCache();

        if (_addUserIcons)
            AddUserIcons(ref _addUserIcons);

        if (!pluginReady) return;

        // 字型圖集照最終顯示倍率建（放大才不糊）；倍率變了（開關或 Dalamud 字級）才重建。
        if (Math.Abs(BarTextScale - fontBuiltScale) > 0.01f)
            SetupFont();

        ui.Draw();
    }

    /// <summary>快捷列／分類的文字倍率：開「跟隨 Dalamud 字型大小」＝Dalamud 字級倍率，關＝1（原行為：文字固定大小）。</summary>
    public static float BarTextScale => Config.FollowDalamudFontSize ? ImGuiEx.UiScale : 1f;

    /// <summary>快捷列／分類寬度與圓餅選單的倍率：開＝Dalamud 字級倍率，關＝整體縮放（原行為）。</summary>
    public static float BarSizeScale => Config.FollowDalamudFontSize ? ImGuiEx.UiScale : ImGuiHelpers.GlobalScale;

    private static float fontBuiltScale = 1f;

    public static void SetupFont()
    {
        Font?.Dispose();
        fontBuiltScale = BarTextScale;
        // 在這裡就算好：OnPreBuild 會在 Dalamud 重建圖集時延後再跑，那時不該再讀可能過期的倍率。
        var sizePx = Math.Min(Math.Max(Config.FontSize * fontBuiltScale, 1), MaxFontSize);
        Font = DalamudApi.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(buildToolkit =>
        {
            buildToolkit.OnPreBuild(tk =>
            {
                var config = new SafeFontConfig { SizePx = sizePx };
                var font = tk.AddDalamudAssetFont(DalamudAsset.NotoSansScMedium, config);
                config.MergeFont = font;
                tk.AddGameSymbol(config);
                tk.SetFontScaleMode(font, FontScaleMode.UndoGlobalScale);
            });
        });
    }

    public void CheckHideOptOuts()
    {
        //pluginInterface.UiBuilder.DisableAutomaticUiHide = false;
        DalamudApi.PluginInterface.UiBuilder.DisableUserUiHide = Config.OptOutGameUIOffHide;
        DalamudApi.PluginInterface.UiBuilder.DisableCutsceneUiHide = Config.OptOutCutsceneHide;
        DalamudApi.PluginInterface.UiBuilder.DisableGposeUiHide = Config.OptOutGPoseHide;
    }

    public static Dictionary<int, string> GetUserIcons() => TextureDictionary.GetUserIcons();

    // TODO: .
    private bool _addUserIcons = false;
    private bool _iconsLR = false;
    private bool _iconsHR = false;
    private void AddUserIcons(ref bool b)
    {
        if (!_iconsLR && !_iconsHR)
        {
            _iconsLR = true;
            _iconsHR = true;
        }

        var iconPath = Config.GetPluginIconPath();

        if (_iconsLR)
            _iconsLR = !textureDictionaryLR.AddUserIcons(iconPath);

        if (_iconsHR)
            _iconsHR = !textureDictionaryHR.AddUserIcons(iconPath);

        if (!(b = _iconsLR || _iconsHR))
            IconBrowserUI.BuildCache(false);
    }

    public void AddUserIcons() => _addUserIcons = true;

    public static void CleanTextures(bool disposing)
    {
        if (disposing)
        {
            textureDictionaryLR.Dispose();
            textureDictionaryHR.Dispose();
            textureDictionaryGSLR.Dispose();
            textureDictionaryGSHR.Dispose();
        }
        else
        {
            textureDictionaryLR.TryEmpty();
            textureDictionaryHR.TryEmpty();
            textureDictionaryGSLR.TryEmpty();
            textureDictionaryGSHR.TryEmpty();
        }
    }

    /// <summary>還沒送出的聊天訊息。<b>順序就是呼叫順序</b>，一般訊息與錯誤訊息共用同一條佇列。</summary>
    private static readonly ConcurrentQueue<(string Message, bool IsError)> PendingChatLines = new();

    public static void PrintEcho(string message) => QueueForFramework($"[QoL Bar] {message}", false);
    public static void PrintError(string message) => QueueForFramework($"[QoL Bar] {message}", true);

    /// <summary>把一則已經組好的訊息排進佇列，並要求在 framework 執行緒上排乾。</summary>
    /// <remarks>
    /// 🔴 <c>ChatGui.Print</c> 寫的是沒有同步的佇列，從別的執行緒呼叫會弄壞所有插件的聊天輸出；
    /// 本插件唯一不在 framework 執行緒的呼叫來源是 IPC 端點 <c>QoLBar.ImportBar</c>。
    /// 已經在 framework 執行緒時 <c>RunOnFrameworkThread</c> 就地執行。自己排佇列是因為
    /// <c>ThreadBoundTaskScheduler</c> 不保序：連印的幾行（含一般與錯誤訊息之間）要維持呼叫順序。
    /// </remarks>
    private static void QueueForFramework(string message, bool isError)
    {
        PendingChatLines.Enqueue((message, isError));
        _ = DalamudApi.Framework.RunOnFrameworkThread(static () =>
        {
            while (PendingChatLines.TryDequeue(out var line))
            {
                if (line.IsError)
                    DalamudApi.ChatGui.PrintError(line.Message);
                else
                    DalamudApi.ChatGui.Print(line.Message);
            }
        });
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing) return;

        // 不變式：Game.Dispose 一定要跑到，否則巨集行數停在上一個長巨集的值、遊戲巨集會多跑殘留的行。
        try
        {
            try { IPC.DisposedProvider.SendMessage(); }
            catch (Exception e) { DalamudApi.LogError("Failed to notify IPC subscribers of disposal", e); }
            try { IPC.Dispose(); }
            catch (Exception e) { DalamudApi.LogError("Failed to unregister IPC", e); }

            Config.Save();
            Config.SaveTempConfig();

            DalamudApi.Framework.Update -= Update;
            DalamudApi.PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfig;
            DalamudApi.PluginInterface.UiBuilder.Draw -= Draw;
            DalamudApi.Dispose();

            ui.Dispose();
        }
        finally
        {
            Game.Dispose();
        }
        CleanTextures(true);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}

public static class Extensions
{
    public static T2 GetDefaultValue<T, T2>(this T _, Expression<Func<T, T2>> expression)
    {
        if (((MemberExpression)expression.Body).Member.GetCustomAttribute(typeof(DefaultValueAttribute)) is DefaultValueAttribute attribute)
            return (T2)attribute.Value;
        else
            return default;
    }

    public static byte[] GetGrayscaleImageData(this Lumina.Data.Files.TexFile tex)
    {
        var rgba = tex.GetRgbaImageData();
        var pixels = rgba.Length / 4;
        var newData = new byte[rgba.Length];
        for (int i = 0; i < pixels; i++)
        {
            var pixel = i * 4;
            var alpha = rgba[pixel + 3];

            if (alpha > 0)
            {
                var avg = (byte)(0.2125f * rgba[pixel] + 0.7154f * rgba[pixel + 1] + 0.0721f * rgba[pixel + 2]);
                newData[pixel] = avg;
                newData[pixel + 1] = avg;
                newData[pixel + 2] = avg;
            }

            newData[pixel + 3] = alpha;
        }
        return newData;
    }

    public static object Cast(this Type Type, object data)
    {
        var DataParam = Expression.Parameter(typeof(object), "data");
        var Body = Expression.Block(Expression.Convert(Expression.Convert(DataParam, data.GetType()), Type));

        var Run = Expression.Lambda(Body, DataParam).Compile();
        var ret = Run.DynamicInvoke(data);
        return ret;
    }
}