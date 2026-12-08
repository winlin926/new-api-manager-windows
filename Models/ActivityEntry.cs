namespace NewApiManager.Models;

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
}
