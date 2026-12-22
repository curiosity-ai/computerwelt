namespace Computerwelt.Emulation.Bash.Interpreter;

/// <summary>
/// An error that fails the command it arose in, with a status of its own, and leaves the shell
/// running.
/// </summary>
internal sealed class CommandFailureException(string message, int exitCode = ExitCodes.Failure)
    : ShellException(ShellErrorKind.Internal, message)
{
    public override int ExitCode => exitCode;
}
