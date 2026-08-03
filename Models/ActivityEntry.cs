using System.Windows.Media;

namespace NewApiManager.Wpf.Models;

internal enum ActivityTone
{
    Success,
    Info,
    Warning,
    Error
}

internal sealed class ActivityEntry
{
    public ActivityEntry(ActivityTone tone, string message)
    {
        Tone = tone;
        Message = message;
        Timestamp = DateTime.Now;
    }

    public ActivityTone Tone { get; }
    public DateTime Timestamp { get; }
    public string Message { get; }
    public string TimeText => Timestamp.ToString("HH:mm");

    public Brush AccentBrush => Tone switch
    {
        ActivityTone.Success => new SolidColorBrush(Color.FromRgb(28, 135, 87)),
        ActivityTone.Warning => new SolidColorBrush(Color.FromRgb(184, 113, 12)),
        ActivityTone.Error => new SolidColorBrush(Color.FromRgb(190, 58, 48)),
        _ => new SolidColorBrush(Color.FromRgb(42, 111, 151))
    };
}
