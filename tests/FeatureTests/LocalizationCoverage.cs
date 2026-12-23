using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SysPulse;

/// <summary>
/// Полнота перевода по исходникам, а не по выбранным вручную примерам: разбираем весь код и всю разметку,
/// и каждая русская строка, которую может увидеть пользователь, обязана быть ключом словаря на всех языках.
/// Новая непереведённая строка роняет этот тест, где бы она ни появилась.
/// </summary>
internal static class LocalizationCoverage
{
    private sealed record Found(string Where, string Text, bool Interpolated, string Call);

    // Технический журнал читает разработчик; он намеренно не переводится.
    private static readonly HashSet<string> LogCalls = new(StringComparer.Ordinal) { "_log", "_log.Invoke", "_log?.Invoke", "Log", "SensorsHost.Log", "TryLog", "LogAppError", "WriteLog", "Diag" };

    // Русские слова, которые код ищет в чужих названиях устройств, а не показывает.
    private static readonly HashSet<string> MatchCalls = new(StringComparer.Ordinal) { "Contains", "StartsWith", "EndsWith", "IndexOf" };

    private static readonly Regex Placeholder = new(@"\{\d+(?:,-?\d+)?(?::[^{}]*)?\}", RegexOptions.CultureInvariant);

    public static void Run()
    {
        string root = SourceRoot();
        T.Check(File.Exists(Path.Combine(root, "Localization.cs")), "coverage: sources found");
        var strings = Sources(root).SelectMany(f => Scan(root, f)).Concat(ScanXaml(root)).ToList();
        // Страховка от «зелёного» теста, который ничего не нашёл.
        T.Check(strings.Count > 400, $"coverage: scanned {strings.Count} Russian strings");

        var keys = Loc.Keys.ToHashSet(StringComparer.Ordinal);
        Report("coverage: every Russian string in the sources is a dictionary key",
            strings.Where(s => !s.Interpolated && !keys.Contains(s.Text)).Select(s => $"{s.Where} [{s.Call}] {s.Text}"));
        // Строка с подставленным значением никогда не совпадёт с ключом: нужен Loc.Format("… {0}", значение).
        Report("coverage: no interpolated Russian strings", strings.Where(s => s.Interpolated).Select(s => $"{s.Where} {s.Text}"));

        var rows = DictionaryRows(root);
        Report("dictionary: no duplicate keys", rows.GroupBy(r => r.Key).Where(g => g.Count() > 1).Select(g => $"{g.Key} (строки {string.Join(", ", g.Select(r => r.Line))})"));
        Report("dictionary: every row has all 10 languages", rows.Where(r => r.Count != Loc.Languages.Length).Select(r => $"строка {r.Line}: {r.Key}"));
        T.Check(rows.Count == keys.Count, $"dictionary: {rows.Count} rows = {keys.Count} keys");

        foreach (var lang in Loc.Languages.Where(l => l.Id != "ru"))
        {
            var missing = new List<string>();
            var cyrillic = new List<string>();
            var holes = new List<string>();
            var shape = new List<string>();
            foreach (string key in keys)
            {
                if (!Loc.TryTranslate(lang.Id, key, out string value) || string.IsNullOrWhiteSpace(value)) { missing.Add(key); continue; }
                if (HasCyrillic(value)) cyrillic.Add($"{key} → {value}");
                if (!Holes(key).SequenceEqual(Holes(value))) holes.Add($"{key} → {value}");
                // Пробелы по краям и переводы строк — часть вёрстки: их потеря склеивает слова.
                if (key.Count(c => c == '\n') != value.Count(c => c == '\n') || key.Contains('\t') != value.Contains('\t')
                    || char.IsWhiteSpace(key[0]) != char.IsWhiteSpace(value[0])) shape.Add($"{key} → {value}");
            }
            Report($"dictionary {lang.Id}: {keys.Count} keys translated", missing);
            Report($"dictionary {lang.Id}: no Russian text left in translations", cyrillic);
            Report($"dictionary {lang.Id}: placeholders match the key", holes);
            Report($"dictionary {lang.Id}: line breaks and tabs match the key", shape);
        }
        FormatsAreValid(keys);
        ScannerSelfTest();
    }

    /// <summary>Каждый шаблон действительно форматируется: опечатка в «{0:0.0}» иначе показала бы пользователю сырой шаблон.</summary>
    private static void FormatsAreValid(IEnumerable<string> keys)
    {
        var bad = new List<string>();
        foreach (string key in keys.Where(k => k.Contains('{')))
            foreach (var lang in Loc.Languages)
            {
                string value = key;
                if (lang.Id != "ru") Loc.TryTranslate(lang.Id, key, out value);
                try { _ = string.Format(value, Enumerable.Repeat((object)1.5, 10).ToArray()); }
                catch (FormatException) { bad.Add($"{lang.Id}: {value}"); }
            }
        Report("dictionary: every template formats without errors", bad.Where(b => !b.Contains(":HH") && !b.Contains(":t}")));
    }

    /// <summary>Сам разбор тоже проверяется: он обязан замечать каждую из ошибок, ради которых написан.</summary>
    private static void ScannerSelfTest()
    {
        const string code = """
            class C {
                void M(int n, System.Action<string> _log) {
                    Show(Loc.T("Ключ один"));
                    Show("Забытая " + "строка");
                    Show($"Потоков: {n}");
                    _log("в журнал");
                    if ("x".Contains("мыш")) Show("English");
                }
            }
            """;
        var found = Scan("self.cs", CSharpSyntaxTree.ParseText(code).GetRoot()).ToList();
        T.Check(found.Count == 3 && found[0].Text == "Ключ один" && found[1].Text == "Забытая строка" && found[2].Interpolated,
            "coverage: scanner sees plain, joined and interpolated strings and skips log and name matching");
    }

    private static void Report(string name, IEnumerable<string> problems)
    {
        var list = problems.Distinct().ToList();
        T.Check(list.Count == 0, list.Count == 0 ? name
            : $"{name}: {list.Count}\n     " + string.Join("\n     ", list.Take(40).Select(p => (p.Length > 220 ? p[..220] + "…" : p).Replace("\t", "\\t").Replace("\n", "\\n"))));
    }

    private static string SourceRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    private static IEnumerable<string> Sources(string root)
    {
        string[] skip = { "bin", "obj", "tests", "publish", "dist", ".git", ".uitest" };
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, file);
            if (rel == "Localization.cs" || skip.Contains(rel.Split(Path.DirectorySeparatorChar)[0])) continue;
            yield return file;
        }
    }

    private static IEnumerable<Found> Scan(string root, string file) =>
        Scan(Path.GetRelativePath(root, file).Replace('\\', '/'), CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot());

    private static IEnumerable<Found> Scan(string name, SyntaxNode tree)
    {
        foreach (var node in tree.DescendantNodes())
        {
            string? text = null;
            bool interpolated = false;
            if (node is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
            {
                // «a» + «b» компилятор складывает в одну строку — ключом служит она целиком.
                if (lit.Parent is BinaryExpressionSyntax up && Fold(up) != null) continue;
                text = lit.Token.ValueText;
            }
            else if (node is BinaryExpressionSyntax sum && Fold(sum) is string folded && !(sum.Parent is BinaryExpressionSyntax parent && Fold(parent) != null)) text = folded;
            else if (node is InterpolatedStringExpressionSyntax interp)
            {
                text = string.Concat(interp.Contents.Select(c => c is InterpolatedStringTextSyntax t ? WithoutPageComments(t.TextToken.ValueText) : "{…}"));
                // Из большой HTML-страницы показываем только строки, где остался русский текст.
                if (text.Contains('\n')) text = string.Join("\n", text.Split('\n').Where(HasCyrillic).Select(l => l.Trim()));
                interpolated = true;
            }
            if (text == null || !HasCyrillic(text)) continue;
            string call = EnclosingCall(node);
            if (LogCalls.Contains(call) || MatchCalls.Contains(call.Split('.')[^1])) continue;
            yield return new Found($"{name}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}", text, interpolated, call);
        }
    }

    private static string WithoutPageComments(string text) => Regex.Replace(text, @"<!--.*?-->|/\*.*?\*/|(?<=^|[\s;{}])//[^\n]*", "", RegexOptions.Singleline);

    private static string? Fold(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.StringLiteralExpression) => l.Token.ValueText,
        ParenthesizedExpressionSyntax p => Fold(p.Expression),
        BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AddExpression) => Fold(b.Left) is string x && Fold(b.Right) is string y ? x + y : null,
        _ => null,
    };

    private static string EnclosingCall(SyntaxNode node)
    {
        for (var p = node.Parent; p is not null and not StatementSyntax and not MemberDeclarationSyntax; p = p.Parent)
        {
            if (p is InvocationExpressionSyntax inv)
                return inv.Parent is ConditionalAccessExpressionSyntax cond && inv.Expression is MemberBindingExpressionSyntax bind
                    ? $"{cond.Expression}.{bind.Name}" : inv.Expression.ToString();
            if (p is ObjectCreationExpressionSyntax made) return "new " + made.Type;
        }
        return "";
    }

    private static IEnumerable<Found> ScanXaml(string root)
    {
        foreach (string file in Directory.EnumerateFiles(root, "*.xaml"))
        {
            string rel = Path.GetFileName(file);
            foreach (var el in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants())
            {
                int line = ((System.Xml.IXmlLineInfo)el).LineNumber;
                foreach (var a in el.Attributes().Where(a => HasCyrillic(a.Value))) yield return new Found($"{rel}:{line}", a.Value, false, a.Name.LocalName);
                foreach (var t in el.Nodes().OfType<XText>().Where(t => HasCyrillic(t.Value))) yield return new Found($"{rel}:{line}", t.Value.Trim(), false, el.Name.LocalName);
            }
        }
    }

    private static List<(string Key, int Line, int Count)> DictionaryRows(string root)
    {
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "Localization.cs"))).GetRoot();
        return tree.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression is IdentifierNameSyntax { Identifier.Text: "Add" })
            .Select(i => (Fold(i.ArgumentList.Arguments[0].Expression) ?? i.ArgumentList.Arguments[0].ToString(),
                i.GetLocation().GetLineSpan().StartLinePosition.Line + 1, i.ArgumentList.Arguments.Count))
            .ToList();
    }

    private static IEnumerable<string> Holes(string s) => Placeholder.Matches(s).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal);

    internal static bool HasCyrillic(string s) => s.Any(c => c is >= '\u0400' and <= '\u04FF');
}
