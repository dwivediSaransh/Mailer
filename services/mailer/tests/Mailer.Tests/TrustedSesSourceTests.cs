using System;
using Mailer.Contracts;
using Mailer.Infrastructure.Feedback;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0116: synthetic SNS/SQS source authentication. The suite pins trusted
/// ingestion, wrong account/region/topic/queue rejection, forged/unauthenticated rejection, replay
/// rejection, malformed-event handling, fail-closed ordering (rejected fixtures never mark the
/// replay guard) and namespace-scoped dedupe. All inputs are local fixtures; no network, cloud or
/// database call is made.
/// </summary>
public sealed class TrustedSesSourceTests
{
    private const string AccountId = "123456789012";
    private const string Region = "us-east-1";
    private const string TopicArn = "arn:aws:sns:us-east-1:123456789012:synthetic-topic";
    private const string QueueArn = "arn:aws:sqs:us-east-1:123456789012:synthetic-queue";
    private const string SourceNamespace = "mailer.synthetic.sns";
    private const string SignatureFixture = "fixture-signature-v1";

    private static TrustedSesSourcePolicy Policy() => new(
        AccountId,
        Region,
        TopicArn,
        QueueArn,
        SourceNamespace);

    private static SyntheticSnsSqsEnvelope Envelope(
        string sourceEventId,
        string accountId = AccountId,
        string region = Region,
        string topicArn = TopicArn,
        string queueArn = QueueArn,
        bool authenticated = true,
        string signature = SignatureFixture) =>
        new(accountId, region, topicArn, queueArn, sourceEventId, signature, authenticated);

    [Fact]
    public void Authenticate_Accepts_Fresh_Trusted_Fixture_And_Returns_Source_Namespace()
    {
        var source = new TrustedSesSource(Policy(), new InMemorySyntheticReplayGuard());

        SourceAuthResult result = source.Authenticate(Envelope("evt_fresh"));

        Assert.True(result.IsTrusted);
        Assert.Null(result.QuarantineReason);
        Assert.Equal(SourceNamespace, result.SourceNamespace);
        Assert.Null(result.Diagnostic);
    }

    [Theory]
    [InlineData("999999999999", Region, TopicArn, QueueArn)]
    [InlineData(AccountId, "eu-west-1", TopicArn, QueueArn)]
    [InlineData(AccountId, Region, "arn:aws:sns:eu-west-1:123456789012:other-topic", QueueArn)]
    [InlineData(AccountId, Region, TopicArn, "arn:aws:sqs:eu-west-1:123456789012:other-queue")]
    public void Authenticate_Rejects_Wrong_Source_Identity(
        string accountId,
        string region,
        string topicArn,
        string queueArn)
    {
        var source = new TrustedSesSource(Policy(), new InMemorySyntheticReplayGuard());

        SourceAuthResult result = source.Authenticate(Envelope("evt_wrong_identity", accountId, region, topicArn, queueArn));

        Assert.False(result.IsTrusted);
        Assert.Equal(DeliveryQuarantineReasons.UnknownSourceNamespace, result.QuarantineReason);
        Assert.Null(result.SourceNamespace);
        Assert.Equal("source identity mismatch", result.Diagnostic);
    }

    [Theory]
    [InlineData(false, SignatureFixture)]
    [InlineData(true, "")]
    [InlineData(true, "   ")]
    public void Authenticate_Rejects_Unauthenticated_Or_Missing_Signature_Fixture(
        bool authenticated,
        string signature)
    {
        var source = new TrustedSesSource(Policy(), new InMemorySyntheticReplayGuard());

        SourceAuthResult result = source.Authenticate(Envelope("evt_unsigned", authenticated: authenticated, signature: signature));

        Assert.False(result.IsTrusted);
        Assert.Equal(DeliveryQuarantineReasons.UnknownSourceNamespace, result.QuarantineReason);
        Assert.Null(result.SourceNamespace);
        Assert.Equal("unauthenticated fixture", result.Diagnostic);
    }

    [Fact]
    public void Authenticate_Rejects_Second_Submission_Of_Same_Source_Event_Id()
    {
        var source = new TrustedSesSource(Policy(), new InMemorySyntheticReplayGuard());

        Assert.True(source.Authenticate(Envelope("evt_replay")).IsTrusted);

        SourceAuthResult replay = source.Authenticate(Envelope("evt_replay"));

        Assert.False(replay.IsTrusted);
        Assert.Equal(DeliveryQuarantineReasons.DuplicateRejection, replay.QuarantineReason);
        Assert.Equal(SourceNamespace, replay.SourceNamespace);
        Assert.Equal("replay detected", replay.Diagnostic);
    }

    [Fact]
    public void Authenticate_Rejects_Null_Envelope_As_Malformed()
    {
        var source = new TrustedSesSource(Policy(), new InMemorySyntheticReplayGuard());

        SourceAuthResult result = source.Authenticate(null!);

        Assert.False(result.IsTrusted);
        Assert.Equal(DeliveryQuarantineReasons.MalformedEvent, result.QuarantineReason);
        Assert.Null(result.SourceNamespace);
        Assert.Equal("null envelope", result.Diagnostic);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Authenticate_Rejects_Missing_Source_Event_Id_As_Malformed(string sourceEventId)
    {
        var source = new TrustedSesSource(Policy(), new InMemorySyntheticReplayGuard());

        SourceAuthResult result = source.Authenticate(Envelope(sourceEventId));

        Assert.False(result.IsTrusted);
        Assert.Equal(DeliveryQuarantineReasons.MalformedEvent, result.QuarantineReason);
        Assert.Null(result.SourceNamespace);
        Assert.Equal("missing source event id", result.Diagnostic);
    }

    [Fact]
    public void Authenticate_Does_Not_Mark_Forged_Or_Unauthenticated_Identity_As_Seen()
    {
        var source = new TrustedSesSource(Policy(), new InMemorySyntheticReplayGuard());

        Assert.False(source.Authenticate(Envelope("evt_poison", accountId: "999999999999")).IsTrusted);
        Assert.False(source.Authenticate(Envelope("evt_poison", authenticated: false)).IsTrusted);

        Assert.True(source.Authenticate(Envelope("evt_poison")).IsTrusted);
    }

    [Fact]
    public void Replay_Is_Scoped_To_The_Trusted_Source_Namespace()
    {
        var guard = new InMemorySyntheticReplayGuard();
        var primary = new TrustedSesSource(Policy(), guard);
        var other = new TrustedSesSource(Policy() with { SourceNamespace = "mailer.synthetic.other" }, guard);

        Assert.True(primary.Authenticate(Envelope("evt_shared")).IsTrusted);
        Assert.True(other.Authenticate(Envelope("evt_shared")).IsTrusted);
        Assert.False(primary.Authenticate(Envelope("evt_shared")).IsTrusted);
    }

    [Fact]
    public void Replay_Guard_Rejects_Blank_Keys_And_Dedupes_Ordinal_Keys()
    {
        var guard = new InMemorySyntheticReplayGuard();

        Assert.False(guard.TryMarkSeen(string.Empty, "evt"));
        Assert.False(guard.TryMarkSeen(SourceNamespace, string.Empty));
        Assert.True(guard.TryMarkSeen(SourceNamespace, "evt"));
        Assert.False(guard.TryMarkSeen(SourceNamespace, "evt"));
        Assert.True(guard.TryMarkSeen("mailer.synthetic.other", "evt"));
    }

    [Fact]
    public void Constructor_Rejects_Incomplete_Policy_And_Null_Dependencies()
    {
        Assert.Throws<ArgumentException>(() =>
            new TrustedSesSource(Policy() with { ExpectedRegion = "  " }, new InMemorySyntheticReplayGuard()));
        Assert.Throws<ArgumentNullException>(() =>
            new TrustedSesSource(null!, new InMemorySyntheticReplayGuard()));
        Assert.Throws<ArgumentNullException>(() =>
            new TrustedSesSource(Policy(), null!));
    }
}