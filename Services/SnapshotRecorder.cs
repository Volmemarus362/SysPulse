using System.Diagnostics;

namespace PulseEye.Services;

/// <summary>Раскладывает очередной снимок датчиков по журналу истории и разбору игровых сессий.</summary>
public sealed class SnapshotRecorder
{
    private readonly HistoryJournal _journal;
    private readonly SessionAnalyzer _sessions;
    private long _lastJournalTicks = -1;

    public SnapshotRecorder(HistoryJournal journal, SessionAnalyzer sessions)
    {
        _journal = journal;
        _sessions = sessions;
    }

    public void Record(SensorSnapshot s)
    {
        // Интервал меряем монотонным счётчиком: перевод часов назад не должен останавливать запись.
        long now = Stopwatch.GetTimestamp();
        if (_lastJournalTicks < 0 || Stopwatch.GetElapsedTime(_lastJournalTicks, now).TotalMilliseconds >= 950)
        {
            _lastJournalTicks = now;
            _journal.Add(s);
        }

        // Кадры — раньше общих данных снимка: по имени игры в них закрывается прежняя сессия и открывается новая,
        // иначе первые фризы новой игры попали бы в отчёт предыдущей.
        if (s.FpsOk && FpsTracker.IsGameActivity(s.FpsLabel))
        {
            if (s.NewFrameTimesMs is { Length: > 0 } frames)
            {
                // Кадры пришли одной порцией за секунду или две: каждому возвращаем его место на шкале времени.
                double left = frames.Sum();
                foreach (double frame in frames)
                {
                    left -= frame;
                    _sessions.AddFrame(frame, s.Time.AddMilliseconds(-Math.Max(0, left)), s.FpsLabel);
                }
            }
            else
            {
                _sessions.AddFpsSnapshot(s.Time, s.Fps, s.FpsLabel);
            }
        }
        _sessions.AddSnapshot(s);
        if (s.GpuOk && (s.GpuThrottleThermal || s.GpuThrottlePower || s.GpuThrottleReliability))
            _sessions.RecordThrottle(s.Time, s.GpuThrottleText);
    }
}
