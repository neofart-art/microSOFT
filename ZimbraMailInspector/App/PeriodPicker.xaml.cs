using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ZimbraInspector;

public partial class PeriodPicker : UserControl
{
    private readonly HashSet<DatePicker> invalidDates = [];
    private TimeZoneInfo zone = SearchPeriod.Zone(null);

    public PeriodPicker()
    {
        InitializeComponent();
        foreach (var picker in new[] { StartDate, EndDate })
        {
            picker.DateValidationError += (_, e) =>
            {
                e.ThrowException = false;
                invalidDates.Add(picker);
                picker.BorderBrush = Brushes.Firebrick;
                Error.Text = "Введите корректную дату и время";
            };
            picker.SelectedDateChanged += (_, _) => invalidDates.Remove(picker);
            picker.PreviewKeyDown += (_, _) => invalidDates.Remove(picker);
        }
        SetZone(zone, reset: true);
    }

    public void SetZone(TimeZoneInfo value, bool reset = false)
    {
        zone = value;
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
        var offset = local.Offset;
        var minutes = offset.Duration().Minutes;
        var label = zone.Id is "Europe/Moscow" or "Russian Standard Time" ? "Московское время" : zone.Id;
        ZoneLabel.Text = $"{label} · UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset.Duration().Hours}" +
            (minutes == 0 ? "" : $":{minutes:00}");
        if (reset) SetDays(0, 0);
    }

    public void SetDays(int beginning, int ending)
    {
        var localToday = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;
        invalidDates.Clear();
        StartDate.SelectedDate = localToday.AddDays(beginning);
        EndDate.SelectedDate = localToday.AddDays(ending);
        StartTime.Text = "00:00";
        EndTime.Text = "23:59";
        ClearError();
    }

    public void CopyFrom(PeriodPicker other)
    {
        invalidDates.Clear();
        StartDate.SelectedDate = other.StartDate.SelectedDate;
        EndDate.SelectedDate = other.EndDate.SelectedDate;
        StartDate.Text = other.StartDate.Text;
        EndDate.Text = other.EndDate.Text;
        StartTime.Text = other.StartTime.Text;
        EndTime.Text = other.EndTime.Text;
        ClearError();
    }

    public (DateTimeOffset Start, DateTimeOffset End) Read()
    {
        ClearError();
        var start = Field(StartDate, StartTime, false);
        var end = Field(EndDate, EndTime, true);
        try { SearchPeriod.Validate(start, end); }
        catch (ArgumentException e)
        {
            MarkError(EndDate, EndTime, e.Message);
            throw;
        }
        return (start, end);
    }

    private DateTimeOffset Field(DatePicker picker, TextBox time, bool end)
    {
        try
        {
            if (invalidDates.Contains(picker) || !DateTime.TryParse(picker.Text, System.Globalization.CultureInfo.CurrentCulture, out var date) ||
                picker.SelectedDate?.Date != date.Date)
                throw new ArgumentException("Введите корректную дату и время");
            return SearchPeriod.Read(date, time.Text, zone, end);
        }
        catch (ArgumentException e)
        {
            MarkError(picker, time, e.Message);
            throw;
        }
    }

    private void MarkError(Control date, Control time, string message)
    {
        Error.Text = message;
        date.BorderBrush = Brushes.Firebrick;
        time.BorderBrush = Brushes.Firebrick;
        time.Focus();
    }

    private void ClearError()
    {
        Error.Text = "";
        foreach (var control in new Control[] { StartDate, StartTime, EndDate, EndTime })
            control.ClearValue(Control.BorderBrushProperty);
    }

    private void Today(object sender, RoutedEventArgs e) => SetDays(0, 0);
    private void Yesterday(object sender, RoutedEventArgs e) => SetDays(-1, -1);
    private void Week(object sender, RoutedEventArgs e) => SetDays(-6, 0);
}
