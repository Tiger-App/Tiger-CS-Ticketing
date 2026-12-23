namespace TigerCS.Tests.Collections.Review;

/// <summary>
/// <c>AutoDispatchService</c> lets one automatic run at a time per process, so a test class that runs it must not run beside another: the second run
/// would be skipped and dispatch nothing.
/// </summary>
[CollectionDefinition(Name)]
public sealed class AutoDispatchRunLockCollection
{
    public const string Name = "Auto dispatch run lock";
}
