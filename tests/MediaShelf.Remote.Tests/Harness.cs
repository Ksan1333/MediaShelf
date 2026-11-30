using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace MediaShelf.Remote.Tests;

/// <summary>テストの印。static のメソッド（void か Task）に付ける。</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute;

public sealed class AssertFailed(string message) : Exception(message);

/// <summary>小さな確かめ方（xUnit の代わり）。</summary>
public static class Check
{
    public static void Eq<T>(T actual, T expected, string? what = null, [CallerArgumentExpression(nameof(actual))] string expr = "")
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new AssertFailed($"{what ?? expr}: 期待 <{expected}>・実際 <{actual}>");
    }

    public static void Seq<T>(IEnumerable<T> actual, IEnumerable<T> expected, string? what = null, [CallerArgumentExpression(nameof(actual))] string expr = "")
    {
        var a = actual.ToList();
        var e = expected.ToList();
        if (!a.SequenceEqual(e)) throw new AssertFailed($"{what ?? expr}: 期待 [{string.Join(", ", e)}]・実際 [{string.Join(", ", a)}]");
    }

    public static void True(bool cond, string? what = null, [CallerArgumentExpression(nameof(cond))] string expr = "")
    {
        if (!cond) throw new AssertFailed(what ?? expr);
    }

    public static void False(bool cond, string? what = null, [CallerArgumentExpression(nameof(cond))] string expr = "")
    {
        if (cond) throw new AssertFailed(what ?? $"偽のはず: {expr}");
    }

    public static T Throws<T>(Action a, string? what = null) where T : Exception
    {
        try { a(); }
        catch (T e) { return e; }
        catch (Exception e) { throw new AssertFailed($"{what ?? "例外"}: {typeof(T).Name} のはずが {e.GetType().Name}（{e.Message}）"); }
        throw new AssertFailed($"{what ?? "例外"}: {typeof(T).Name} が出ませんでした");
    }
}

public static class CheckAsync
{
    public static async Task<T> Throws<T>(Func<Task> a, string? what = null) where T : Exception
    {
        try { await a(); }
        catch (T e) { return e; }
        catch (Exception e) { throw new AssertFailed($"{what ?? "例外"}: {typeof(T).Name} のはずが {e.GetType().Name}（{e.Message}）"); }
        throw new AssertFailed($"{what ?? "例外"}: {typeof(T).Name} が出ませんでした");
    }
}

/// <summary>消える作業フォルダー。</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "msremote-" + Guid.NewGuid().ToString("N")[..12]);

    public TempDir() => Directory.CreateDirectory(Path);

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--serve", var port, var work]) return await DevServe.RunAsync(int.Parse(port, System.Globalization.CultureInfo.InvariantCulture), work);
        var filter = args.FirstOrDefault();
        var tests = typeof(Program).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(m => m.GetCustomAttribute<TestAttribute>() is not null)
            .Where(m => filter is null || $"{m.DeclaringType!.Name}.{m.Name}".Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.DeclaringType!.Name).ThenBy(m => m.MetadataToken)
            .ToList();
        var failed = 0;
        var sw = Stopwatch.StartNew();
        foreach (var m in tests)
        {
            var name = $"{m.DeclaringType!.Name}.{m.Name}";
            var t0 = Stopwatch.StartNew();
            try
            {
                var r = m.Invoke(null, null);
                if (r is Task task) await task;
                Console.WriteLine($"  ok    {name} ({t0.ElapsedMilliseconds} ms)");
            }
            catch (Exception e)
            {
                var inner = e is TargetInvocationException { InnerException: { } ie } ? ie : e;
                failed++;
                Console.WriteLine($"  FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
                if (inner is not AssertFailed) Console.WriteLine(inner.StackTrace);
                else Console.WriteLine(inner.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains(".cs:")));
            }
        }
        Console.WriteLine($"{tests.Count - failed} / {tests.Count} 通過（{sw.Elapsed.TotalSeconds:F1} 秒）");
        return failed == 0 ? 0 : 1;
    }
}
