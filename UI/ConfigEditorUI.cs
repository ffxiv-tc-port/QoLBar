using System;
using System.Numerics;
using System.Text;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Utility;
using static QoLBar.BarCfg;
using static QoLBar.ShCfg;

namespace QoLBar;

// I hate this file with a passion
public static class ConfigEditorUI
{
    private static int _inputPos = 0;
    // 冷卻技能下拉的標籤按列記住（表與翻譯在載入後都不變）；只在 UI 執行緒讀寫。
    private static readonly Dictionary<uint, string> cooldownActionNames = new();
    private static unsafe int GetCursorPosCallback(ImGuiInputTextCallbackDataPtr data)
    {
        _inputPos = data.CursorPos;
        return 0;
    }

    private static void DrawInsertPrivateCharPopup(ref string input)
    {
        if (ImGui.BeginPopup($"Private Use Popup##{ImGui.GetCursorPos()}"))
        {
            var temp = input;
            static void InsertString(ref string str, string ins)
            {
                var bytes = Encoding.UTF8.GetBytes(str).ToList();
                _inputPos = Math.Min(_inputPos, bytes.Count);
                var newBytes = Encoding.UTF8.GetBytes(ins);
                for (int i = 0; i < newBytes.Length; i++)
                    bytes.Insert(_inputPos++, newBytes[i]);
                str = Encoding.UTF8.GetString(bytes.ToArray());
            }

            var bI = 0;
            void DrawButton(int i)
            {
                if (bI % 15 != 0)
                    ImGui.SameLine();

                var str = $"{(char)i}";
                ImGui.SetWindowFontScale(1.5f);
                if (ImGui.Button(str, new Vector2(36 * ImGuiEx.UiScale)))
                {
                    InsertString(ref temp, str);
                    QoLBar.Config.Save();
                }
                ImGui.SetWindowFontScale(1);
                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();
                    ImGui.SetWindowFontScale(4);
                    ImGui.TextUnformatted(str);
                    ImGui.SetWindowFontScale(1);
                    ImGui.TextUnformatted($"{(Dalamud.Game.Text.SeIconChar)i}");
                    ImGui.EndTooltip();
                }

                bI++;
            }


            for (var i = 0xE020; i <= 0xE02B; i++)
                DrawButton(i);
            for (var i = 0xE031; i <= 0xE035; i++)
                DrawButton(i);
            for (var i = 0xE038; i <= 0xE044; i++)
                DrawButton(i);
            for (var i = 0xE048; i <= 0xE04E; i++)
                DrawButton(i);
            for (var i = 0xE050; i <= 0xE08A; i++)
                DrawButton(i);
            for (var i = 0xE08F; i <= 0xE0C6; i++)
                DrawButton(i);
            for (var i = 0xE0D0; i <= 0xE0DB; i++)
                DrawButton(i);

            input = temp;

            ImGui.EndPopup();
        }
    }

    private static void AddRightClickPrivateUsePopup(ref string input)
    {
        if (ImGui.IsItemHovered() && ImGui.IsMouseReleased(ImGuiMouseButton.Right))
            ImGui.OpenPopup($"Private Use Popup##{ImGui.GetCursorPos()}");

        DrawInsertPrivateCharPopup(ref input);
    }

    public static void AutoPasteIcon(ShCfg sh)
    {
        if (!IconBrowserUI.iconBrowserOpen || !IconBrowserUI.doPasteIcon) return;

        var split = sh.Name.Split(new[] { "##" }, 2, StringSplitOptions.None);
        var split2 = split[0].Split(new[] { "::" }, 2, StringSplitOptions.None);
        sh.Name = $"{split2[0]}::{IconBrowserUI.pasteIcon}" + (split.Length > 1 ? $"##{split[1]}" : "");
        QoLBar.Config.Save();
        IconBrowserUI.doPasteIcon = false;
    }

    public static void EditShortcutConfigBase(ShCfg sh, bool editing, bool hasIcon)
    {
        EditShortcutName(sh, editing);
        ImGuiEx.SetItemTooltip(("Start or end the name with ::x where x is a number to use icons, i.e. \"::2914\".\n" +
                               "Use ## anywhere in the name to make the text afterwards into a tooltip,\ni.e. \"Name##This is a Tooltip\".").Loc()
                               + (hasIcon ?
                                   ("\n\nIcons accept arguments between \"::\" and their ID. I.e. \"::f21\".\n" +
                                   "\t' f ' - Applies the hotbar frame.\n" +
                                   "\t' n ' - Removes the hotbar frame.\n" +
                                   "\t' l ' - Uses the low resolution icon.\n" +
                                   "\t' h ' - Uses the high resolution icon if it exists.\n" +
                                   "\t' g ' - Changes the icon to grayscale.\n" +
                                   "\t' r ' - Reverses the icon.").Loc()
                                   : string.Empty));

        var _t = (int)sh.Type;
        ImGui.TextUnformatted("Type".Loc());
        ImGui.RadioButton("Command".Loc(), ref _t, 0);
        ImGui.SameLine(ImGui.GetWindowWidth() / 3);
        ImGui.RadioButton("Category".Loc(), ref _t, 1);
        ImGui.SameLine(ImGui.GetWindowWidth() / 3 * 2);
        ImGui.RadioButton("Spacer".Loc(), ref _t, 2);
        ImGui.RadioButton("Plugin Menu".Loc(), ref _t, 3);
        ImGuiEx.SetItemTooltip(("Automatically lists every loaded plugin, clicking a plugin will open its interface.\n" +
                               "Plugins without a main interface are dimmed and will open their settings instead.").Loc());
        if (_t != (int)sh.Type)
        {
            sh.Type = (ShortcutType)_t;
            if (sh.Type == ShortcutType.Category)
                sh.SubList ??= new List<ShCfg>();

            if (editing)
                QoLBar.Config.Save();
        }

        if (sh.Type is not ShortcutType.Spacer and not ShortcutType.PluginMenu && (sh.Type != ShortcutType.Category || sh.Mode == ShortcutMode.Default))
        {
            var height = ImGui.GetFontSize() * Math.Min(sh.Command.Split('\n').Length + 1, 7) + ImGui.GetStyle().FramePadding.Y * 2; // ImGui issue #238: can't disable multiline scrollbar and it appears a whole line earlier than it should, so thats cool I guess

            unsafe
            {
                // 打字時只改記憶體，離開輸入框才存檔（卸載時也會存）。
                ImGui.InputTextMultiline("Command".Loc() + "##Input", ref sh.Command, 65535, new Vector2(0, height), ImGuiInputTextFlags.CallbackAlways, GetCursorPosCallback);
                if (ImGui.IsItemDeactivatedAfterEdit() && editing)
                    QoLBar.Config.Save();
            }
            AddRightClickPrivateUsePopup(ref sh.Command);
            ImGuiEx.SetItemTooltip(("You can use right click to add special game symbols, additionally,\n" +
                                   "there are custom commands that only work from shortcuts.\n" +
                                   "\t' //m0 ' - Executes individual macro #0 (up to //m99).\n" +
                                   "\t' //m100 ' - Executes shared macro #0 (up to //m199).\n" +
                                   "\t' //m ' - Begins or ends a custom macro. The following lines\n" +
                                   "will execute as a macro instead of a shortcut (allowing for\n" +
                                   "/wait, /macrolock, etc), until //m is used again, up to 30 lines.\n" +
                                   "\t' //i <ID/Name> ' - Uses an item, cannot be used with //m.\n" +
                                   "\t' // <Comment> ' - Adds a comment.").Loc());
        }
    }

    public static unsafe bool EditShortcutName(ShCfg sh, bool editing)
    {
        var ret = ImGui.InputText("Name".Loc(), ref sh.Name, 256, ImGuiInputTextFlags.CallbackAlways, GetCursorPosCallback);
        AddRightClickPrivateUsePopup(ref sh.Name);

        if (ret && editing)
            QoLBar.Config.Save();

        return ret;
    }

    public static bool EditShortcutMode(ShortcutUI sh)
    {
        var _m = (int)sh.Config.Mode;
        ImGui.TextUnformatted("Mode".Loc());
        ImGuiEx.SetItemTooltip(("Changes the behavior when pressed.\n" +
                               "Note: Not intended to be used with categories containing subcategories.").Loc());

        ImGui.RadioButton("Default".Loc(), ref _m, 0);
        ImGuiEx.SetItemTooltip("Default behavior, categories must be set to this to edit their shortcuts!".Loc());

        ImGui.SameLine(ImGui.GetWindowWidth() / 3);
        ImGui.RadioButton("Incremental".Loc(), ref _m, 1);
        ImGuiEx.SetItemTooltip("Executes each line/shortcut in order over multiple presses.".Loc());

        ImGui.SameLine(ImGui.GetWindowWidth() / 3 * 2);
        ImGui.RadioButton("Random".Loc(), ref _m, 2);
        ImGuiEx.SetItemTooltip("Executes a random line/shortcut when pressed.".Loc());

        if (_m != (int)sh.Config.Mode)
        {
            sh.Config.Mode = (ShortcutMode)_m;

            if (sh.Config.Mode == ShortcutMode.Random)
            {
                var c = Math.Max(1, (sh.Config.Type == ShortcutType.Category) ? sh.children.Count : sh.Config.Command.Split('\n').Length);
                sh.Config._i = (int)(QoLBar.FrameCount % c);
            }
            else
            {
                sh.Config._i = 0;
            }

            QoLBar.Config.Save();

            return true;
        }

        return false;
    }

    public static bool EditShortcutColor(ShortcutUI sh)
    {
        var color = ImGui.ColorConvertU32ToFloat4(sh.Config.Color);
        color.W += sh.Config.ColorAnimation / 255f; // Temporary
        var changed = ImGui.ColorEdit4("Color".Loc(), ref color, ImGuiColorEditFlags.NoDragDrop | ImGuiColorEditFlags.AlphaPreviewHalf);
        if (changed)
        {
            sh.Config.Color = ImGui.ColorConvertFloat4ToU32(color);
            sh.Config.ColorAnimation = Math.Max((int)Math.Round(color.W * 255) - 255, 0);
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();

        return changed;
    }

    public static void EditShortcutCategoryOptions(ShortcutUI sh)
    {
        ImGui.SliderInt("Button Width".Loc(), ref sh.Config.CategoryWidth, 0, 200);
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();
        ImGuiEx.SetItemTooltip("Set to 0 to use text width.".Loc());

        ImGui.SliderInt("Columns".Loc(), ref sh.Config.CategoryColumns, 0, 12);
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();
        ImGuiEx.SetItemTooltip(("Number of shortcuts in each row before starting another.\n" +
                               "Set to 0 to specify infinite.").Loc());

        ImGui.DragFloat("Scale".Loc(), ref sh.Config.CategoryScale, 0.002f, 0.7f, 2f, "%.2f");
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();

        ImGui.DragFloat("Font Scale".Loc(), ref sh.Config.CategoryFontScale, 0.0018f, 0.5f, 1.0f, "%.2f");
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();

        var spacing = new Vector2(sh.Config.CategorySpacing[0], sh.Config.CategorySpacing[1]);
        if (ImGui.DragFloat2("Spacing".Loc(), ref spacing, 0.12f, 0, 32, "%.f"))
        {
            sh.Config.CategorySpacing[0] = (int)spacing.X;
            sh.Config.CategorySpacing[1] = (int)spacing.Y;
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();

        if (ImGui.Checkbox("Open on Hover".Loc(), ref sh.Config.CategoryOnHover))
            QoLBar.Config.Save();
        ImGui.SameLine(ImGui.GetWindowWidth() / 2);
        if (ImGui.Checkbox("Close When Not Hovered".Loc(), ref sh.Config.CategoryHoverClose))
            QoLBar.Config.Save();

        if (ImGui.Checkbox("Stay Open on Selection".Loc(), ref sh.Config.CategoryStaysOpen))
            QoLBar.Config.Save();
        ImGuiEx.SetItemTooltip("Keeps the category open when pressing shortcuts within it.\nMay not work if the shortcut interacts with other plugins.".Loc());
        ImGui.SameLine(ImGui.GetWindowWidth() / 2);
        if (ImGui.Checkbox("No Background".Loc(), ref sh.Config.CategoryNoBackground))
            QoLBar.Config.Save();
    }

    public static void EditShortcutIconOptions(ShortcutUI sh)
    {
        ImGui.DragFloat("Zoom".Loc(), ref sh.Config.IconZoom, 0.005f, 1.0f, 5.0f, "%.2f");
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();

        var offset = new Vector2(sh.Config.IconOffset[0], sh.Config.IconOffset[1]);
        if (ImGui.DragFloat2("Offset".Loc(), ref offset, 0.0005f, -0.5f, 0.5f, "%.3f"))
        {
            sh.Config.IconOffset[0] = offset.X;
            sh.Config.IconOffset[1] = offset.Y;
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();

        var r = (float)(sh.Config.IconRotation * 180 / Math.PI) % 360;
        if (ImGui.DragFloat("Rotation".Loc(), ref r, 0.2f, -360, 360, "%.f"))
        {
            if (r < 0)
                r += 360;
            sh.Config.IconRotation = (float)(r / 180 * Math.PI);
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();

        static string formatName(Lumina.Excel.Sheets.Action a)
        {
            if (!cooldownActionNames.TryGetValue(a.RowId, out var name))
            {
                cooldownActionNames[a.RowId] = name = a.RowId switch
                {
                    0 => "None".Loc(),
                    847 => "[847] " + "Item".Loc(),
                    _ => $"[{a.RowId}] {a.Name}"
                };
            }
            return name;
        }
        if (ImGuiEx.ExcelSheetCombo<Lumina.Excel.Sheets.Action>("Cooldown Action ID".Loc(), out var action, s => s.GetRowOrDefault(sh.Config.CooldownAction) is { } a ? formatName(a) : sh.Config.CooldownAction.ToString(),
            ImGuiComboFlags.None, (a, s) => (a.RowId == 0 || a is { CooldownGroup: > 0, ClassJobCategory.RowId: > 0 }) && formatName(a).Contains(s, StringComparison.CurrentCultureIgnoreCase),
            a => ImGui.Selectable(formatName(a), sh.Config.CooldownAction == a.RowId)))
        {
            sh.Config.CooldownAction = action.Value.RowId;

            if (sh.Config.CooldownAction == 0)
                sh.Config.CooldownStyle = 0;

            QoLBar.Config.Save();
        }

        if (sh.Config.CooldownAction > 0)
        {
            var save = ImGui.CheckboxFlags("##CooldownNumber", ref sh.Config.CooldownStyle, (int)ImGuiEx.IconSettings.CooldownStyle.Number);
            ImGuiEx.SetItemTooltip("Number".Loc());
            ImGui.SameLine();
            save |= ImGui.CheckboxFlags("##CooldownDisable", ref sh.Config.CooldownStyle, (int)ImGuiEx.IconSettings.CooldownStyle.Disable);
            ImGuiEx.SetItemTooltip("Darken (Forces the icon frame)".Loc());
            ImGui.SameLine();
            save |= ImGui.CheckboxFlags("##CooldownDefault", ref sh.Config.CooldownStyle, (int)ImGuiEx.IconSettings.CooldownStyle.Cooldown);
            ImGuiEx.SetItemTooltip("Default Spinner (Forces the icon frame)".Loc());
            ImGui.SameLine();
            save |= ImGui.CheckboxFlags("##CooldownGCD", ref sh.Config.CooldownStyle, (int)ImGuiEx.IconSettings.CooldownStyle.GCDCooldown);
            ImGuiEx.SetItemTooltip("Orange GCD Spinner".Loc());
            ImGui.SameLine();
            save |= ImGui.CheckboxFlags("Cooldown Style Flags".Loc() + "##CooldownCharge", ref sh.Config.CooldownStyle, (int)ImGuiEx.IconSettings.CooldownStyle.ChargeCooldown);
            ImGuiEx.SetItemTooltip("Charge Spinner".Loc());
            if (save)
                QoLBar.Config.Save();
        }
    }

    public static void EditBarGeneralOptions(BarUI bar)
    {
        if (ImGui.InputText("Name".Loc(), ref bar.Config.Name, 256))
            QoLBar.Config.Save();

        var _dock = (int)bar.Config.DockSide;
        if (ImGui.Combo("Side".Loc(), ref _dock, (ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0
                ? "Top".Loc() + "\0" + "Right".Loc() + "\0" + "Bottom".Loc() + "\0" + "Left".Loc() + "\0" + "Undocked".Loc()
                : "Top".Loc() + "\0" + "Right".Loc() + "\0" + "Bottom".Loc() + "\0" + "Left".Loc()))
        {
            bar.Config.DockSide = (BarDock)_dock;
            if (bar.Config.DockSide == BarDock.Undocked && bar.Config.Visibility == BarVisibility.Slide)
                bar.Config.Visibility = BarVisibility.Always;
            bar.Config.Position[0] = 0;
            bar.Config.Position[1] = 0;
            bar.Config.LockedPosition = false;
            QoLBar.Config.Save();
            bar.SetupPivot();
        }

        if (bar.IsDocked)
        {
            var topbottom = bar.Config.DockSide == BarDock.Top || bar.Config.DockSide == BarDock.Bottom;
            var _align = (int)bar.Config.Alignment;
            ImGui.Text("Alignment".Loc());
            ImGui.RadioButton(topbottom ? "Left".Loc() : "Top".Loc(), ref _align, 0);
            ImGui.SameLine(ImGui.GetWindowWidth() / 3);
            ImGui.RadioButton("Center".Loc(), ref _align, 1);
            ImGui.SameLine(ImGui.GetWindowWidth() / 3 * 2);
            ImGui.RadioButton(topbottom ? "Right".Loc() : "Bottom".Loc(), ref _align, 2);
            if (_align != (int)bar.Config.Alignment)
            {
                bar.Config.Alignment = (BarAlign)_align;
                QoLBar.Config.Save();
                bar.SetupPivot();
            }

            var _visibility = (int)bar.Config.Visibility;
            ImGui.Text("Animation".Loc());
            ImGui.RadioButton("Slide".Loc(), ref _visibility, 0);
            ImGui.SameLine(ImGui.GetWindowWidth() / 3);
            ImGui.RadioButton("Immediate".Loc(), ref _visibility, 1);
            ImGui.SameLine(ImGui.GetWindowWidth() / 3 * 2);
            ImGui.RadioButton("Always Visible".Loc(), ref _visibility, 2);
            if (_visibility != (int)bar.Config.Visibility)
            {
                bar.Config.Visibility = (BarVisibility)_visibility;
                QoLBar.Config.Save();
            }

            if (bar.Config.Visibility != BarVisibility.Always)
            {
                ImGui.DragFloat("Reveal Area Scale".Loc(), ref bar.Config.RevealAreaScale, 0.01f, 0.0f, 1.0f, "%.2f");
                if (ImGui.IsItemDeactivatedAfterEdit())
                    QoLBar.Config.Save();
            }
        }
        else
        {
            var _visibility = (int)bar.Config.Visibility;
            ImGui.Text("Animation".Loc());
            ImGui.RadioButton("Immediate".Loc(), ref _visibility, 1);
            ImGui.SameLine(ImGui.GetWindowWidth() / 2);
            ImGui.RadioButton("Always Visible".Loc(), ref _visibility, 2);
            if (_visibility != (int)bar.Config.Visibility)
            {
                bar.Config.Visibility = (BarVisibility)_visibility;
                QoLBar.Config.Save();
            }
        }

        Keybind.KeybindInput(bar.Config);

        if (ImGui.Checkbox("Edit Mode".Loc(), ref bar.Config.Editing))
        {
            if (!bar.Config.Editing)
                Game.ExecuteCommand("/echo <se> " + "You can right click on the bar itself (the black background) to reopen this settings menu! You can also use shift + right click to add a new shortcut as well.".Loc());
            QoLBar.Config.Save();
        }
        ImGui.SameLine(ImGui.GetWindowWidth() / 2);
        if (ImGui.Checkbox("Click Through".Loc(), ref bar.Config.ClickThrough))
            QoLBar.Config.Save();
        ImGuiEx.SetItemTooltip(("WARNING: This will prevent you from interacting with this bar.\n" +
                               "To edit the settings again, you will need to use the \"O\" button\n" +
                               "next to the bar's name inside the general config.").Loc());

        if (ImGui.Checkbox("Lock Position".Loc(), ref bar.Config.LockedPosition))
            QoLBar.Config.Save();
        if (bar.IsDocked && bar.Config.Visibility != BarVisibility.Always)
        {
            ImGui.SameLine(ImGui.GetWindowWidth() / 2);
            if (ImGui.Checkbox("Hint".Loc(), ref bar.Config.Hint))
                QoLBar.Config.Save();
            ImGuiEx.SetItemTooltip("Will prevent the bar from sleeping, increasing CPU load.".Loc());
        }

        if (!bar.Config.LockedPosition)
        {
            var pos = bar.VectorPosition;
            var area = bar.UsableArea;
            var max = (area.X > area.Y) ? area.X : area.Y;
            if (ImGui.DragFloat2(bar.IsDocked ? "Offset".Loc() : "Position".Loc(), ref pos, 1, -max, max, "%.f"))
            {
                bar.Config.Position[0] = Math.Min(pos.X / area.X, 1);
                bar.Config.Position[1] = Math.Min(pos.Y / area.Y, 1);
                if (bar.IsDocked)
                    bar.SetupPivot();
                else
                    bar._setPos = true;
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
                QoLBar.Config.Save();
        }
    }

    public static void EditBarStyleOptions(BarUI bar)
    {
        ImGui.SliderInt("Button Width".Loc(), ref bar.Config.ButtonWidth, 0, 200);
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();
        ImGuiEx.SetItemTooltip("Set to 0 to use text width.".Loc());

        ImGui.SliderInt("Columns".Loc(), ref bar.Config.Columns, 0, 12);
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();
        ImGuiEx.SetItemTooltip(("Number of shortcuts in each row before starting another.\n" +
                               "Set to 0 to specify infinite.").Loc());

        ImGui.DragFloat("Scale".Loc(), ref bar.Config.Scale, 0.002f, 0.7f, 2.0f, "%.2f");
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();

        ImGui.DragFloat("Font Scale".Loc(), ref bar.Config.FontScale, 0.0018f, 0.5f, 1.0f, "%.2f");
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();

        var spacing = new Vector2(bar.Config.Spacing[0], bar.Config.Spacing[1]);
        if (ImGui.DragFloat2("Spacing".Loc(), ref spacing, 0.12f, 0, 32, "%.f"))
        {
            bar.Config.Spacing[0] = (int)spacing.X;
            bar.Config.Spacing[1] = (int)spacing.Y;
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            QoLBar.Config.Save();

        if (ImGui.Checkbox("No Background".Loc(), ref bar.Config.NoBackground))
            QoLBar.Config.Save();
    }

    public static void DisplayRightClickDeleteMessage(string text = "Right click to delete!") =>
        DalamudApi.ShowNotification($"\t\t\t{text.Loc()}\t\t\t\n\n", NotificationType.Info);
}