using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.EntityFrameworkCore;
using SubathonManager.Core;
using SubathonManager.Core.Events;
using SubathonManager.Core.Models;
using SubathonManager.Data;

namespace SubathonManager.UI;

public partial class MainWindow {
    private void CapBtn_Click(object? sender, RoutedEventArgs e) {
        if (CapPopup.IsOpen) {
            CapPopup.IsOpen = false;
            return;
        }

        using AppDbContext db = _factory.CreateDbContext();
        SubathonData? subathon = db.SubathonDatas.AsNoTracking().FirstOrDefault(s => s.IsActive);
        if (subathon == null) return;

        if (subathon.CapDateTime.HasValue) {
            DateTime cap = subathon.CapDateTime.Value;
            CapDatePicker.SelectedDate = new DateTimeOffset(cap.Date);
            CapHourInput.Text = cap.Hour.ToString("D2");
            CapMinuteInput.Text = cap.Minute.ToString("D2");
            CapCurrentLabel.Text = $"Cap: {cap:MMM d, h:mm tt}";
        }
        else {
            CapDatePicker.SelectedDate = new DateTimeOffset(DateTime.Today);
            CapHourInput.Text = DateTime.Now.AddHours(1).Hour.ToString("D2");
            CapMinuteInput.Text = "00";
            CapCurrentLabel.Text = "No cap set";
        }

        TimeCapSection.IsVisible = !subathon.IsSubathonReversed();
        if (subathon.CapMilliseconds > 0) {
            string cap = Utils.FormatShortDuration(TimeSpan.FromMilliseconds(subathon.CapMilliseconds.Value));
            TimeCapInput.Text = cap;
            TimeCapCurrentLabel.Text = $"Max time: {cap}";
        }
        else {
            TimeCapInput.Text = "";
            TimeCapCurrentLabel.Text = "No max time set";
        }

        CapValidationMsg.Text = "";
        TimeCapValidationMsg.Text = "";
        CapPopup.IsOpen = true;
    }

    private void CapDatePicker_SelectedDateChanged(object? sender, DatePickerSelectedValueChangedEventArgs e) {
        ValidateCapInput();
    }

    private void CapTime_TextChanged(object? sender, TextChangedEventArgs e) {
        ValidateCapInput();
    }

    private void TimeCapInput_TextChanged(object? sender, TextChangedEventArgs e) {
        ValidateTimeCapInput();
    }

    private bool ValidateCapInput() {
        if (CapDatePicker.SelectedDate == null) {
            CapValidationMsg.Text = "Please select a date.";
            SetCapBtn.IsEnabled = false;
            return false;
        }

        if (!int.TryParse(CapHourInput.Text, out int hour) || hour < 0 || hour > 23) {
            CapValidationMsg.Text = "Hour must be 0-23.";
            SetCapBtn.IsEnabled = false;
            return false;
        }

        if (!int.TryParse(CapMinuteInput.Text, out int minute) || minute < 0 || minute > 59) {
            CapValidationMsg.Text = "Minute must be 0-59.";
            SetCapBtn.IsEnabled = false;
            return false;
        }

        DateTime picked = CapDatePicker.SelectedDate.Value.Date.AddHours(hour).AddMinutes(minute);
        if (picked <= DateTime.Now) {
            CapValidationMsg.Text = "Cap must be in the future.";
            SetCapBtn.IsEnabled = false;
            return false;
        }

        CapValidationMsg.Text = "";
        SetCapBtn.IsEnabled = true;
        return true;
    }

    private bool ValidateTimeCapInput() {
        bool valid = Utils.ParseDurationString(TimeCapInput.Text ?? "") > TimeSpan.Zero;
        TimeCapValidationMsg.Text = valid ? "" : "Enter a duration, e.g. 100h or 4d6h.";
        SetTimeCapBtn.IsEnabled = valid;
        return valid;
    }

    private void SetCap_Click(object? sender, RoutedEventArgs e) {
        if (!ValidateCapInput()) return;

        int hour = int.Parse(CapHourInput.Text!);
        int minute = int.Parse(CapMinuteInput.Text!);
        DateTime capDateTime = CapDatePicker.SelectedDate!.Value.Date.AddHours(hour).AddMinutes(minute);
        SaveCap(subathon => subathon.CapDateTime = capDateTime);
    }

    private void ClearCap_Click(object? sender, RoutedEventArgs e) {
        SaveCap(subathon => subathon.CapDateTime = null);
    }

    private void SetTimeCap_Click(object? sender, RoutedEventArgs e) {
        if (!ValidateTimeCapInput()) return;

        var capMs = (long)Utils.ParseDurationString(TimeCapInput.Text!).TotalMilliseconds;
        SaveCap(subathon => subathon.CapMilliseconds = capMs);
    }

    private void ClearTimeCap_Click(object? sender, RoutedEventArgs e) {
        SaveCap(subathon => subathon.CapMilliseconds = null);
    }

    private void SaveCap(Action<SubathonData> apply) {
        using AppDbContext db = _factory.CreateDbContext();
        SubathonData? subathon = db.SubathonDatas.FirstOrDefault(s => s.IsActive);
        if (subathon == null) return;

        apply(subathon);
        db.SaveChanges();
        CapPopup.IsOpen = false;

        SubathonData? snapshot = db.SubathonDatas
            .Where(x => x.Id == subathon.Id && x.IsActive)
            .Include(x => x.Multiplier)
            .AsNoTracking()
            .FirstOrDefault();
        if (snapshot != null)
            SubathonEvents.RaiseSubathonDataUpdate(snapshot, DateTime.Now);
    }
}