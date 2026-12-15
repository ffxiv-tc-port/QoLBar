using Dalamud.Bindings.ImGui;

namespace QoLBar.Conditions;

public class JobCondition : ICondition, IDrawableCondition, IArgCondition, IConditionCategory
{
    public string ID => "j";
    public string ConditionName => "Job".Loc();
    public string CategoryName => "Job".Loc();
    public int DisplayPriority => 0;
    public bool Check(dynamic arg) => DalamudApi.ObjectTable.LocalPlayer is { } player && player.ClassJob.RowId == (uint)arg;
    public string GetTooltip(CndCfg cndCfg) => null;
    public string GetSelectableTooltip(CndCfg cndCfg) => "Advanced condition.".Loc();
    public void Draw(CndCfg cndCfg)
    {
        var jobs = DalamudApi.DataManager.GetExcelSheet<Lumina.Excel.Sheets.ClassJob>();
        var r = jobs.GetRowOrDefault((uint)cndCfg.Arg);
        if (!ImGui.BeginCombo("##Job", r?.Name.ToString())) return;

        foreach (var j in jobs)
        {
            if (j.RowId == 0) continue;
            // 顯示中文職業名，ImGui ID 沿用原本的英文簡稱。
            if (!ImGui.Selectable($"{j.Name}###{j.Abbreviation}", j.RowId == cndCfg.Arg)) continue;

            cndCfg.Arg = j.RowId;
            QoLBar.Config.Save();
        }
        ImGui.EndCombo();
    }
    public dynamic GetDefaultArg(CndCfg cndCfg) => DalamudApi.ObjectTable.LocalPlayer is { } player ? player.ClassJob.RowId : 0;
}