using System.Reflection;

namespace Pricing.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute;

public static class Check
{
    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }

    public static void Throws<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new Exception($"expected {typeof(TException).Name}");
    }
}

/// <summary>Exécute chaque méthode statique marquée [Test] de l'assembly.</summary>
public static class TestRunner
{
    public static int Main()
    {
        var failed = 0;
        var tests = Assembly.GetExecutingAssembly().GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<TestAttribute>() is not null).ToList();
        foreach (var t in tests)
        {
            try { t.Invoke(null, null); Console.WriteLine($"PASS {t.Name}"); }
            catch (TargetInvocationException e) { failed++; Console.WriteLine($"FAIL {t.Name}: {e.InnerException!.Message}"); }
        }
        Console.WriteLine($"{tests.Count - failed}/{tests.Count} passed");
        return failed == 0 && tests.Count > 0 ? 0 : 1;
    }
}
