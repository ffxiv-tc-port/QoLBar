using System;
using System.Collections.Generic;

namespace QoLBar;

// 本檔契約：匯入的、從設定檔讀進來的列／捷徑／條件組，在交給 UI 與存檔之前都先過這裡。之後的程式碼可以假設：
// 字串與清單不為 null、陣列長度足夠、列舉在定義範圍內、熱鍵鍵碼在 1～255（或 0＝沒有）、倍率是正的有限值、
// `_i` 不為負、條件 ID 不為 null（匯入的還保證認得）、條件參數是基本型別。合法值一律原樣保留。
// 純函式：不碰遊戲、不碰 ImGui、不寫檔，任何執行緒都可以呼叫。
public static class ImportNormalizer
{
    public static void Normalize(BarCfg bar)
    {
        bar.Name ??= string.Empty;
        bar.ShortcutList = NormalizeList(bar.ShortcutList ?? new List<ShCfg>());
        bar.DockSide = Defined(bar.DockSide, BarCfg.BarDock.Bottom);
        bar.Alignment = Defined(bar.Alignment, BarCfg.BarAlign.Center);
        bar.Visibility = Defined(bar.Visibility, BarCfg.BarVisibility.Always);
        bar.Position = FloatPair(bar.Position);
        bar.Spacing = IntPair(bar.Spacing, 8, 4);
        bar.Hotkey = Hotkey(bar.Hotkey);
        bar.Scale = PositiveScale(bar.Scale);
        bar.FontScale = PositiveScale(bar.FontScale);
    }

    public static void Normalize(ShCfg sh)
    {
        sh.Name ??= string.Empty;
        sh.Command ??= string.Empty;
        sh.Type = Defined(sh.Type, ShCfg.ShortcutType.Command);
        sh.Mode = Defined(sh.Mode, ShCfg.ShortcutMode.Default);
        if (sh.SubList != null || sh.Type is ShCfg.ShortcutType.Category or ShCfg.ShortcutType.PluginMenu)
            sh.SubList = NormalizeList(sh.SubList ?? new List<ShCfg>());
        sh.IconOffset = FloatPair(sh.IconOffset);
        sh.CategorySpacing = IntPair(sh.CategorySpacing, 8, 4);
        sh.Hotkey = Hotkey(sh.Hotkey);
        sh.CategoryScale = PositiveScale(sh.CategoryScale);
        sh.CategoryFontScale = PositiveScale(sh.CategoryFontScale);

        var count = sh.Type == ShCfg.ShortcutType.Category ? sh.SubList.Count : sh.Command.Split('\n').Length;
        sh._i = count > 0 ? Math.Clamp(sh._i, 0, count - 1) : 0;
    }

    /// <param name="keepUnknown">讀設定檔時為 true：不認得的條件留著（設定視窗會列出來讓使用者自己刪），匯入時才移除。</param>
    /// <returns>因為 ID 不認得而移除的條件數。</returns>
    public static int Normalize(CndSetCfg set, bool keepUnknown = false)
    {
        set.Name ??= string.Empty;
        set.Conditions ??= new List<CndCfg>();

        var removed = 0;
        for (var i = set.Conditions.Count - 1; i >= 0; i--)
        {
            var c = set.Conditions[i];
            // 條件表還沒建（插件尚未就緒）時無從判斷，ID 只擋 null。
            if (c == null || c.ID == null || !keepUnknown && ConditionManager.IsReady && ConditionManager.GetCondition(c.ID) == null)
            {
                set.Conditions.RemoveAt(i);
                if (c != null) removed++;
                continue;
            }

            c.Operator = Defined(c.Operator, ConditionManager.BinaryOperator.AND);
            object arg = c.Arg;
            if (arg is not (string or bool or long or int or double or float or decimal))
                c.Arg = 0;
            // 這個參數是條件組編號，搬移／刪除條件組時會拿來和整數比較；不是數字就當成「沒有這一組」。
            else if (c.ID == Conditions.ConditionSetCondition.constID && arg is string or bool)
                c.Arg = -1;
        }

        return removed;
    }

    private static List<ShCfg> NormalizeList(List<ShCfg> list)
    {
        list.RemoveAll(sh => sh == null);
        foreach (var sh in list)
            Normalize(sh);
        return list;
    }

    private static T Defined<T>(T value, T fallback) where T : struct, Enum => Enum.IsDefined(value) ? value : fallback;

    private static float[] FloatPair(float[] a)
    {
        var x = a is { Length: > 0 } && float.IsFinite(a[0]) ? a[0] : 0f;
        var y = a is { Length: > 1 } && float.IsFinite(a[1]) ? a[1] : 0f;
        return a is { Length: 2 } && x == a[0] && y == a[1] ? a : new[] { x, y };
    }

    private static int[] IntPair(int[] a, int defaultX, int defaultY)
        => a is { Length: 2 } ? a : new[] { a is { Length: > 0 } ? a[0] : defaultX, a is { Length: > 1 } ? a[1] : defaultY };

    private static float PositiveScale(float scale) => float.IsFinite(scale) && scale > 0 ? scale : 1f;

    private static int Hotkey(int hotkey) => Keybind.IsValidHotkey(hotkey) ? hotkey : 0;
}
