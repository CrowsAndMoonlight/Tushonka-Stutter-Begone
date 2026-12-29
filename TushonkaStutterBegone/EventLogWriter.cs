using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BepInEx.Logging;

namespace TushonkaStutterBegone;

internal sealed class EventLogWriter
{
    private readonly BlockingCollection<object> _queue = new(new ConcurrentQueue<object>());
    private readonly Thread _thread;
    private readonly string _path;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ManualLogSource _log;

    public EventLogWriter(string path, JsonSerializerOptions jsonOptions, ManualLogSource log)
    {
        _path = path;
        _jsonOptions = jsonOptions;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "TushonkaStutterBegone.Writer" };
        _thread.Start();
    }

    public void Enqueue(object record)
    {
        try
        {
            if (!_queue.IsAddingCompleted) _queue.Add(record);
        }
        catch (InvalidOperationException) { }
    }

    public void Complete()
    {
        try { _queue.CompleteAdding(); }
        catch (ObjectDisposedException) { }
    }

    public void Join(int millisecondsTimeout)
    {
        try
        {
            if (_thread.IsAlive) _thread.Join(millisecondsTimeout);
        }
        catch { }
    }

    private void Run()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            foreach (var record in _queue.GetConsumingEnumerable())
            {
                try
                {
                    writer.WriteLine(JsonSerializer.Serialize(record, record.GetType(), _jsonOptions));
                }
                catch (Exception ex)
                {
                    TryLogError($"serialize {record.GetType().Name} failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            TryLogError($"event writer failed for {_path}: {ex.Message}");
        }
    }

    private void TryLogError(string message)
    {
        try { _log.LogError($"[Tushonka-Stutter-Begone] {message}"); }
        catch { }
    }
}
