namespace NotPad.Core.Sync;

/// <summary>A sync folder was refused; <see cref="Problem"/> says why and nothing was saved.</summary>
internal sealed class SyncConfigurationException(SyncProblem problem, string message) : Exception(message)
{
    public SyncProblem Problem { get; } = problem;
}