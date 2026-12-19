using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace RobloxBlocker;

// UTC is obtained over HTTPS, then advanced with a monotonic timer. Unavailable or
// stale time fails closed. This is not a defense against a Windows administrator.
public sealed class Schedule
{
    private sealed class Data { public bool Enabled { get; set; } public string Start { get; set; } = "22:00"; public string End { get; set; } = "07:00"; public int UtcOffsetMinutes { get; set; } = 180; }
    private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RobloxBlocker");
    private static readonly string FileName = Path.Combine(Dir, "schedule.json");
    private readonly object gate = new();
    private Data data;
    private DateTimeOffset? utc;
    private long stamp;
    private bool fetching;
    public Schedule() { try { data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FileName)) ?? new(); } catch { data = new(); } }
    public (bool enabled, string start, string end, int offset) Settings { get { lock (gate) return (data.Enabled, data.Start, data.End, data.UtcOffsetMinutes); } }
    public void Save(bool enabled, string start, string end, int offset)
    {
        if (!TimeSpan.TryParseExact(start, @"hh\:mm", null, out _) || !TimeSpan.TryParseExact(end, @"hh\:mm", null, out _) || offset < -720 || offset > 840 || start == end)
            throw new ArgumentException("Use HH:mm, different start and end, and a UTC offset from -720 to 840 minutes.");
        lock (gate) { var next = new Data { Enabled = enabled, Start = start, End = end, UtcOffsetMinutes = offset }; Directory.CreateDirectory(Dir); var tmp = FileName + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(next)); File.Move(tmp, FileName, true); data = next; }
    }
    public bool IsActive()
    {
        lock (gate)
        {
            if (!data.Enabled) return true;
            double age = utc.HasValue ? Stopwatch.GetElapsedTime(stamp).TotalMinutes : double.MaxValue;
            if (age > 30 && !fetching) { fetching = true; _ = RefreshAsync(); }
            if (!utc.HasValue || age > 1440) return true; // fail closed
            if (!TimeSpan.TryParseExact(data.Start, @"hh\:mm", null, out var start) || !TimeSpan.TryParseExact(data.End, @"hh\:mm", null, out var end) || start == end) return true;
            var now = utc.Value.Add(Stopwatch.GetElapsedTime(stamp)).ToOffset(TimeSpan.FromMinutes(data.UtcOffsetMinutes)).TimeOfDay;
            return start < end ? now >= start && now < end : now >= start || now < end;
        }
    }
    private async Task RefreshAsync()
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            using var req = new HttpRequestMessage(HttpMethod.Head, "https://www.microsoft.com/");
            using var response = await client.SendAsync(req);
            var time = response.Headers.Date;
            if (response.IsSuccessStatusCode && time.HasValue) lock (gate) { utc = time.Value; stamp = Stopwatch.GetTimestamp(); }
        }
        catch { }
        finally { lock (gate) fetching = false; }
    }
}
