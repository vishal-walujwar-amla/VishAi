namespace ReportScheduler.Services.Profiler;

/// <summary>States of a fix. Stored as the display text.</summary>
public static class FixState
{
    public const string Detected = "Detected";
    public const string Investigating = "Investigating";
    public const string CandidateReady = "Candidate Ready";
    public const string Testing = "Testing";
    public const string AwaitingReview = "Awaiting Review";
    public const string Approved = "Approved";
    public const string Applied = "Applied";
    public const string Verifying = "Verifying";
    public const string Done = "Done";
    public const string ManualFixRequired = "Manual Fix Required";
    public const string TestFailed = "Test Failed";
    public const string Rejected = "Rejected";
    public const string DeploymentFailed = "Deployment Failed";
    public const string VerificationFailed = "Verification Failed";
    public const string RolledBack = "Rolled Back";

    public static readonly string[] Main = { Detected, Investigating, CandidateReady, Testing, AwaitingReview, Approved, Applied, Verifying, Done };
    public static readonly string[] Side = { ManualFixRequired, TestFailed, Rejected, DeploymentFailed, VerificationFailed, RolledBack };
    public static readonly string[] All = Main.Concat(Side).ToArray();
    /// <summary>States a reviewer or deployer has to act on (the Fix Review queue).</summary>
    public static readonly string[] ReviewQueue = { AwaitingReview, Approved, Verifying, VerificationFailed, DeploymentFailed };
}

/// <summary>
/// The only place where a fix changes state. Pure and unit-tested: every action names the states it may start from, so for example Approved can only
/// be reached from Awaiting Review (after a passed test), and Done only from Verifying.
/// </summary>
public static class FixWorkflow
{
    public const string Investigate = "investigate";
    public const string SaveCandidate = "candidate";
    public const string MarkManual = "manual-required";
    public const string StartTest = "test-start";
    public const string TestPassed = "test-pass";
    public const string TestFailedAction = "test-fail";
    public const string Approve = "approve";
    public const string Reject = "reject";
    public const string RequestChanges = "request-changes";
    public const string Applied = "applied";
    public const string ApplyFailed = "apply-failed";
    public const string ChecksPassed = "verify-checks-passed";
    public const string ChecksFailed = "verify-checks-failed";
    public const string Accept = "accept";
    public const string RejectVerification = "verify-reject";
    public const string RolledBack = "rolled-back";
    public const string Reopen = "reopen";
    public const string Stale = "stale";

    private static readonly Dictionary<string, (string[] From, string To)> Rules = new()
    {
        [Investigate] = (new[] { FixState.Detected }, FixState.Investigating),
        [SaveCandidate] = (new[] { FixState.Detected, FixState.Investigating, FixState.ManualFixRequired, FixState.CandidateReady, FixState.TestFailed, FixState.AwaitingReview, FixState.Approved, FixState.DeploymentFailed }, FixState.CandidateReady),
        [MarkManual] = (new[] { FixState.Detected, FixState.Investigating }, FixState.ManualFixRequired),
        [StartTest] = (new[] { FixState.CandidateReady, FixState.TestFailed, FixState.AwaitingReview }, FixState.Testing),
        [TestPassed] = (new[] { FixState.Testing }, FixState.AwaitingReview),
        [TestFailedAction] = (new[] { FixState.Testing }, FixState.TestFailed),
        [Approve] = (new[] { FixState.AwaitingReview }, FixState.Approved),
        [Reject] = (new[] { FixState.AwaitingReview, FixState.Approved }, FixState.Rejected),
        [RequestChanges] = (new[] { FixState.AwaitingReview, FixState.Approved, FixState.VerificationFailed }, FixState.Investigating),
        [Applied] = (new[] { FixState.Approved, FixState.DeploymentFailed }, FixState.Applied),
        [ApplyFailed] = (new[] { FixState.Approved, FixState.DeploymentFailed }, FixState.DeploymentFailed),
        [ChecksPassed] = (new[] { FixState.Applied, FixState.Verifying, FixState.VerificationFailed }, FixState.Verifying),
        [ChecksFailed] = (new[] { FixState.Applied, FixState.Verifying, FixState.VerificationFailed }, FixState.VerificationFailed),
        [Accept] = (new[] { FixState.Verifying }, FixState.Done),
        [RejectVerification] = (new[] { FixState.Verifying }, FixState.VerificationFailed),
        [RolledBack] = (new[] { FixState.Applied, FixState.Verifying, FixState.VerificationFailed, FixState.Done }, FixState.RolledBack),
        [Reopen] = (new[] { FixState.Rejected, FixState.RolledBack, FixState.ManualFixRequired }, FixState.Investigating),
        [Stale] = (new[] { FixState.CandidateReady, FixState.Testing, FixState.TestFailed, FixState.AwaitingReview, FixState.Approved, FixState.DeploymentFailed }, FixState.Investigating),
    };

    public static string? Next(string state, string action) =>
        Rules.TryGetValue(action, out var r) && r.From.Contains(state) ? r.To : null;

    public static bool Can(string state, string action) => Next(state, action) is not null;

    public static IEnumerable<string> ActionsFrom(string state) => Rules.Where(r => r.Value.From.Contains(state)).Select(r => r.Key);
}
