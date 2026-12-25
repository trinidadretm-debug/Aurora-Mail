using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AuroraMail.Helpers;

/// <summary>Diálogo para elegir una fecha y hora futuras.</summary>
public static class DateTimePrompt
{
    public static async Task<DateTime?> AskAsync(FrameworkElement root, string title, string? note = null)
    {
        var start = DateTime.Now.AddHours(1);
        var date = new CalendarDatePicker { Header = L.T("Fecha"), Date = start, MinDate = DateTimeOffset.Now.Date, HorizontalAlignment = HorizontalAlignment.Stretch };
        var time = new TimePicker { Header = L.T("Hora"), ClockIdentifier = "24HourClock", Time = new TimeSpan(start.Hour, 0, 0) };
        var error = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Text = note ?? "" };
        DateTime? result = null;
        var dlg = new ContentDialog
        {
            XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = title, PrimaryButtonText = L.T("Aceptar"), CloseButtonText = L.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary, Content = new StackPanel { Spacing = 12, Width = 320, Children = { date, time, error } }
        };
        dlg.PrimaryButtonClick += (_, a) =>
        {
            var when = date.Date is { } d ? d.LocalDateTime.Date + time.Time : (DateTime?)null;
            if (when == null || when <= DateTime.Now) { error.Text = L.T("Elige una fecha y hora futuras."); a.Cancel = true; return; }
            result = when;
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary ? result : null;
    }
}
