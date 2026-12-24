using System;
using System.Collections.Generic;
using System.Linq;

namespace SysPulse.Services.Fans;

/// <summary>Точка кривой «температура → целевой процент вентилятора».</summary>
public readonly record struct FanCurvePoint(double TempC, double Percent);

/// <summary>
/// Кривая пресета. Значения процента ограничены 0..100; между точками — линейная интерполяция,
/// ниже первой точки — её процент, выше последней — её процент.
/// </summary>
public sealed class FanCurve
{
    private readonly FanCurvePoint[] _points;

    public FanCurve(IEnumerable<FanCurvePoint> points)
    {
        if (points == null) throw new ArgumentNullException(nameof(points));
        var sorted = points
            .Select(p => new FanCurvePoint(p.TempC, ClampPercent(p.Percent)))
            .OrderBy(p => p.TempC)
            .ToArray();
        if (sorted.Length == 0) throw new ArgumentException("The curve must contain at least one point.", nameof(points));
        for (var i = 1; i < sorted.Length; i++)
        {
            if (sorted[i].TempC - sorted[i - 1].TempC < 0.0001)
                throw new ArgumentException("Curve point temperatures must be distinct.", nameof(points));
        }
        _points = sorted;
    }

    public IReadOnlyList<FanCurvePoint> Points => _points;

    public double MinTempC => _points[0].TempC;
    public double MaxTempC => _points[_points.Length - 1].TempC;
    /// <summary>Минимальный процент на кривой (пол вентилятора при низких температурах).</summary>
    public double FloorPercent => _points.Min(p => p.Percent);

    public double Evaluate(double tempC)
    {
        if (double.IsNaN(tempC)) return _points[0].Percent;
        if (tempC <= _points[0].TempC) return _points[0].Percent;
        var last = _points[_points.Length - 1];
        if (tempC >= last.TempC) return last.Percent;
        for (var i = 1; i < _points.Length; i++)
        {
            var a = _points[i - 1];
            var b = _points[i];
            if (tempC <= b.TempC)
            {
                var t = (tempC - a.TempC) / (b.TempC - a.TempC);
                return ClampPercent(a.Percent + (b.Percent - a.Percent) * t);
            }
        }
        return last.Percent;
    }

    private static double ClampPercent(double value) =>
        double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 100);
}

/// <summary>Встроенные кривые пресетов. Пользовательские можно передать через FanControlOptions.Curves.</summary>
public static class FanCurves
{
    public static FanCurve Quiet { get; } = new(new[]
    {
        new FanCurvePoint(0, 20),
        new FanCurvePoint(45, 25),
        new FanCurvePoint(60, 40),
        new FanCurvePoint(70, 55),
        new FanCurvePoint(80, 80),
        new FanCurvePoint(85, 100),
    });

    public static FanCurve Game { get; } = new(new[]
    {
        new FanCurvePoint(0, 30),
        new FanCurvePoint(45, 40),
        new FanCurvePoint(55, 55),
        new FanCurvePoint(65, 70),
        new FanCurvePoint(75, 90),
        new FanCurvePoint(80, 100),
    });

    public static FanCurve Max { get; } = new(new[]
    {
        new FanCurvePoint(0, 100),
        new FanCurvePoint(100, 100),
    });

    /// <summary>Исходный шаблон редактора. Используется как нейтральный предпросмотр для «Авто».</summary>
    public static FanCurve InitialTemplate { get; } = new(new[]
    {
        new FanCurvePoint(35, 25),
        new FanCurvePoint(50, 42),
        new FanCurvePoint(65, 64),
        new FanCurvePoint(75, 84),
        new FanCurvePoint(83, 100),
    });

    /// <summary>Постоянная кривая для ручного процента.</summary>
    public static FanCurve Manual(int percent)
    {
        double p = Math.Clamp(percent, 0, 100);
        return new FanCurve(new[] { new FanCurvePoint(0, p), new FanCurvePoint(100, p) });
    }

    /// <summary>Допустимая пользовательская кривая или null, если точки некорректны.</summary>
    public static FanCurve? TryCreate(IEnumerable<FanCurvePoint>? points)
    {
        if (points == null) return null;
        try
        {
            var curve = new FanCurve(points);
            return curve.Points.Count >= 2 ? curve : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Фактическая кривая режима. Тот же выбор использует и регулятор оборотов, и график в интерфейсе,
    /// поэтому пресет и редактируемая кривая не могут разойтись. Для «Авто» регулятор кривую не применяет.
    /// </summary>
    public static FanCurve ForMode(string? mode, IEnumerable<FanCurvePoint>? custom = null, int manualPercent = 50) =>
        (mode ?? "auto").Trim().ToLowerInvariant() switch
        {
            "quiet" => Quiet,
            "game" => Game,
            "max" => Max,
            "manual" => Manual(manualPercent),
            "custom" => TryCreate(custom) ?? Game,
            _ => Game,
        };

    public static IReadOnlyDictionary<FanPreset, FanCurve> Default { get; } = new Dictionary<FanPreset, FanCurve>
    {
        [FanPreset.Quiet] = Quiet,
        [FanPreset.Game] = Game,
        [FanPreset.Max] = Max,
    };
}
