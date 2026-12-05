using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Decred.UnitTests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class UnitTestAttribute : Attribute { }

public static class Assert
{
    public static void True(bool condition, string message = null)
    {
        if (!condition)
            throw new Exception(message ?? "Expected condition to be true, but was false.");
    }

    public static void False(bool condition, string message = null)
    {
        if (condition)
            throw new Exception(message ?? "Expected condition to be false, but was true.");
    }

    public static void Equal<T>(T expected, T actual, string message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception(message ?? $"Expected <{expected}>, actual <{actual}>.");
    }

    public static void NotNull(object obj, string message = null)
    {
        if (obj == null)
            throw new Exception(message ?? "Expected non-null value.");
    }

    public static void Null(object obj, string message = null)
    {
        if (obj != null)
            throw new Exception(message ?? $"Expected null, actual <{obj}>.");
    }

    public static void Contains(string expectedSubstring, string actual, string message = null)
    {
        if (actual == null || !actual.Contains(expectedSubstring, StringComparison.Ordinal))
            throw new Exception(message ?? $"Expected '{actual}' to contain '{expectedSubstring}'.");
    }

    public static async Task<TEx> ThrowsAsync<TEx>(Func<Task> action) where TEx : Exception
    {
        try
        {
            await action();
        }
        catch (TEx ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new Exception($"Expected {typeof(TEx).Name}, but got {ex.GetType().Name}: {ex.Message}", ex);
        }
        throw new Exception($"Expected {typeof(TEx).Name}, but no exception was thrown.");
    }

    public static TEx Throws<TEx>(Action action) where TEx : Exception
    {
        try
        {
            action();
        }
        catch (TEx ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new Exception($"Expected {typeof(TEx).Name}, but got {ex.GetType().Name}: {ex.Message}", ex);
        }
        throw new Exception($"Expected {typeof(TEx).Name}, but no exception was thrown.");
    }
}

public sealed class StubHttpMessageHandler : HttpMessageHandler
{
    readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

    public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler;
    }

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        : this((req, _) => Task.FromResult(handler(req))) { }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => _handler(request, cancellationToken);

    public static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string filter = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--filter")
                filter = args[i + 1];
        }

        var methods = Assembly.GetExecutingAssembly()
            .GetTypes()
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .OrderBy(m => m.Name, StringComparer.Ordinal))
            .Where(m => m.GetCustomAttribute<UnitTestAttribute>() != null)
            .Where(m => filter == null ||
                $"{m.DeclaringType.Name}.{m.Name}".Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        int passed = 0;
        int failed = 0;

        foreach (var method in methods)
        {
            var name = $"{method.DeclaringType.Name}.{method.Name}";
            try
            {
                var result = method.Invoke(null, null);
                if (result is Task task)
                    await task;
                Console.WriteLine($"PASS: {name}");
                passed++;
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                Console.WriteLine($"FAIL: {name} - {tie.InnerException.GetType().Name}: {tie.InnerException.Message}");
                failed++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL: {name} - {ex.GetType().Name}: {ex.Message}");
                failed++;
            }
        }

        Console.WriteLine($"SUMMARY: {passed} passed, {failed} failed");
        return failed > 0 ? 1 : 0;
    }
}
