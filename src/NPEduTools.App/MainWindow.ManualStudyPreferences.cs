using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class MainWindow
{
    private int? _savedManualLead;
    private bool _readingLead, _leadDirty;

    private ManualStudyPreferencesStore LeadStore => new(ManualStudyPreferencesStore.PathFor(_pipe));

    private void ReadManualStudyPreferences()
    {
        try
        {
            _savedManualLead = LeadStore.Read().DisplayLeadSeconds;
            if (_leadDirty) UpdateManualLead();
            else ShowSavedLead();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            _savedManualLead = null;
            if (_leadDirty && LeadSeconds().HasValue) UpdateManualLead();
            else ShowSavedLead();
        }
    }

    private void ShowSavedLead(bool saved = false)
    {
        _readingLead = true;
        try
        {
            ManualDisplayLead.Text = _savedManualLead is { } seconds
                ? (seconds / 60.0).ToString("0.##", CultureInfo.InvariantCulture) : "";
        }
        finally { _readingLead = false; }
        UpdateManualLead(saved);
    }

    private static string LeadLabel(int seconds) => seconds switch
    {
        0 => "准时显示",
        < 60 => $"提前 {seconds} 秒",
        _ when seconds % 60 == 0 => $"提前 {seconds / 60} 分钟",
        _ => $"提前 {seconds / 60} 分 {seconds % 60} 秒"
    };

    private int? LeadSeconds() =>
        decimal.TryParse(ManualDisplayLead.Text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var minutes) &&
        minutes is >= 0 and <= 30 && (minutes == 0 || minutes * 60 >= 0.5m)
            ? (int)Math.Round(minutes * 60, MidpointRounding.AwayFromZero) : null;

    private void ManualLeadChanged(object sender, TextChangedEventArgs e)
    {
        if (!_readingLead && SaveManualDisplayLeadButton is not null) UpdateManualLead();
    }

    private void UpdateManualLead(bool saved = false)
    {
        int? value = LeadSeconds();
        _leadDirty = value != _savedManualLead || value is null && ManualDisplayLead.Text.Length != 0;
        SaveManualDisplayLeadButton.IsEnabled = _leadDirty && value.HasValue;
        ResetManualLead.Visibility = _leadDirty && _savedManualLead.HasValue ? Visibility.Visible : Visibility.Collapsed;
        ManualDisplayLeadMessage.Text = _savedManualLead switch
        {
            null when !_leadDirty => "无法读取提前时间。原文件已保留，请重新设置。",
            _ when value is null => "请输入 0–30 分钟，最小单位为秒。填 0 准时显示。",
            null => "尚未保存。保存将替换无法读取的原设置。",
            int current when _leadDirty => $"尚未保存 · 当前{LeadLabel(current)}",
            int current when saved => $"已保存 · {LeadLabel(current)}，已有预约不变。",
            int current => $"当前{LeadLabel(current)} · 可设 0–30 分钟"
        };
    }

    private void ResetManualLeadClicked(object sender, RoutedEventArgs e) => ShowSavedLead();

    private void SaveManualDisplayLead(object sender, RoutedEventArgs e)
    {
        if (!_leadDirty || LeadSeconds() is not { } seconds) return;
        try
        {
            LeadStore.Save(new(DisplayLeadSeconds: seconds));
            _savedManualLead = seconds;
            ShowSavedLead(saved: true);
            _noiseWindow?.RefreshManualLead();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ManualDisplayLeadMessage.Text = "保存失败，请检查设置目录的访问权限。";
        }
    }
}
