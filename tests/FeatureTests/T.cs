/// <summary>Маленький общий счётчик проверок: каждая тема живёт в своём файле и печатает результат в одном формате.</summary>
internal static class T
{
    private static int _passed, _failed;

    public static void Check(bool condition, string name)
    {
        if (condition) { Interlocked.Increment(ref _passed); Console.WriteLine("PASS " + name); }
        else { Interlocked.Increment(ref _failed); Console.WriteLine("FAIL " + name); }
    }

    /// <summary>Проверка не выполнялась: например, среда запрещает запись в HKCU\...\Run.</summary>
    public static void Skip(string name) => Console.WriteLine("SKIP " + name);

    /// <summary>Исключение внутри группы — это провал группы, а не остановка всех остальных проверок.</summary>
    public static void Run(Action group)
    {
        try { group(); }
        catch (Exception ex) { Check(false, $"{group.Method.DeclaringType?.Name}: {ex}"); }
    }

    public static int Summary()
    {
        Console.WriteLine($"\nTOTAL: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }
}
