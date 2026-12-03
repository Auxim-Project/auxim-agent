namespace Auxim.Cli;

internal enum CliExecutionMode { Legacy, Context }

internal static class CliStartup
{
    public static CliExecutionMode? InteractiveMode(string[] args) => args switch
    {
        [] => CliExecutionMode.Legacy,
        ["--context"] => CliExecutionMode.Context,
        ["--context", ..] => throw new ArgumentException("Usage: auxim --context"),
        _ => null,
    };
}
