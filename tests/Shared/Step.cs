namespace PoPunkouterSoftware.Tests;

/// <summary>
/// Names the step that failed inside a grouped test. The tiers are capped (Unit 100, Integration 50, E2E 25 + 25),
/// so related checks run as steps of one <c>_GroupNN</c> test; without a label a red report said only "Group03".
/// A failure now reads <c>[step Queue_CloudRun_…] original message</c>, with the original as the inner exception.
/// </summary>
internal static class Step
{
    public static async Task RunAsync(string name, Func<Task> body)
    {
        try
        {
            await body();
        }
        catch (Exception ex) when (ex is not StepException)
        {
            throw new StepException(name, ex);
        }
    }

    public static void Run(string name, Action body)
    {
        try
        {
            body();
        }
        catch (Exception ex) when (ex is not StepException)
        {
            throw new StepException(name, ex);
        }
    }
}

/// <summary>A failed step of a grouped test; the message leads with the step's name.</summary>
internal sealed class StepException(string step, Exception inner)
    : Xunit.Sdk.XunitException($"[step {step}] {inner.Message}", inner);
