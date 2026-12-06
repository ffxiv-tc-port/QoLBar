using System;
using System.Collections.Generic;

namespace QoLBar;

// 本檔契約：匯入的列／捷徑／條件組在交給 UI 與存檔之前都先過這裡。之後的程式碼可以假設：
// 字串與清單不為 null、陣列長度足夠、列舉在定義範圍內、熱鍵鍵碼在 1～255（或 0＝沒有）、
// `_i` 不為負、條件 ID 都認得、條件參數是基本型別。合法值一律原樣保留。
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

        var count = sh.Type == ShCfg.ShortcutType.Category ? sh.SubList.Count : sh.Command.Split('\n').Length;
        sh._i = count > 0 ? Math.Clamp(sh._i, 0, count - 1) : 0;
    }

    /// <returns>因為 ID 不認得而移除的條件數。</returns>
    public static int Normalize(CndSetCfg set)
    {
        set.Name ??= string.Empty;
        set.Conditions ??= new List<CndCfg>();

        var removed = 0;
        for (var i = set.Conditions.Count - 1; i >= 0; i--)
        {
            var c = set.Conditions[i];
            // 條件表還沒建（插件尚未就緒）時無從判斷，ID 只擋 null。
            if (c == null || c.ID == null || ConditionManager.IsReady && ConditionManager.GetCondition(c.ID) == null)
            {
                set.Conditions.RemoveAt(i);
                if (c != null) removed++;
                continue;
            }

            c.Operator = Defined(c.Operator, ConditionManager.BinaryOperator.AND);
            object arg = c.Arg;
            if (arg is not (string or bool or long or int or double or float or decimal))
                c.Arg = 0;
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

    private static int Hotkey(int hotkey) => Keybind.IsValidHotkey(hotkey) ? hotkey : 0;
}
