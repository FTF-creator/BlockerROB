using System.Text.Json;
namespace RobloxBlocker;
public static class AttemptHistory
{
    private static readonly object Gate = new();
    private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RobloxBlocker");
    public static readonly string FileName = Path.Combine(Dir, "attempts.jsonl");
    public static void Terminated(string name, int pid)
    {
        try { lock (Gate) { Directory.CreateDirectory(Dir); File.AppendAllText(FileName, JsonSerializer.Serialize(new { timeUtc = DateTimeOffset.UtcNow, process = name, pid, action = "terminated", note = "observed running process; timestamp uses Windows clock" }) + Environment.NewLine); } } catch { }
    }
}
