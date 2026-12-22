using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Playwright;
using Xunit;

namespace Computerwelt.Playwright.Tests;

/// <summary>The request filter's answers to the driver, which nobody waits for: a failed one is observed.</summary>
public sealed class RouteDecisionTests
{
    private const string FAILURE = "the context closed under a route decision";

    // Answers what the filter asks of a route - its request's URL - and fails every call on it.
    public class ClosedRoute : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Request" => Create<IRequest, ClosedRoute>(),
            "get_Url" => "http://allowed.example/",
            _ => Task.FromException(new PlaywrightException(FAILURE)),
        };
    }

    [Theory]
    [InlineData("allowed.example")]    // ContinueAsync
    [InlineData("other.example")]      // AbortAsync
    public void A_decision_the_driver_fails_is_observed(string allowed)
    {
        var unobserved = 0;

        void Count(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Any(static x => x.Message == FAILURE))
            {
                Interlocked.Increment(ref unobserved);
            }
        }

        TaskScheduler.UnobservedTaskException += Count;

        try
        {
            Decide(allowed);

            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Count;
        }

        Assert.Equal(0, unobserved);
    }

    // A frame of its own, so nothing here keeps the failed task alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Decide(string allowed) =>
        PlaywrightSession.Decide(
            DispatchProxy.Create<IRoute, ClosedRoute>(),
            new NavigationPolicy(new PlaywrightOptions { AllowedHosts = [allowed] }));
}
