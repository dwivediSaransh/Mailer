using System;
using Mailer.Application.Intake;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused unit tests for <see cref="AttachmentPolicy"/>: size bounds, expiry, allowlisted media types,
/// private opaque reference validation, and scan verdict enforcement.
/// </summary>
public sealed class AttachmentPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 18, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static AttachmentCandidate ValidCandidate(
        string? reference = "att-fixture-001",
        string? contentType = "application/pdf",
        long sizeBytes = 4096,
        DateTimeOffset? expiresAt = null,
        AttachmentScanVerdict? scanVerdict = AttachmentScanVerdict.Clean) =>
        new(
            Reference: reference,
            ContentType: contentType,
            SizeBytes: sizeBytes,
            ExpiresAt: expiresAt ?? Now.AddMinutes(15),
            ScanVerdict: scanVerdict);

    [Theory]
    [InlineData("application/pdf", "application/pdf", 1)]
    [InlineData("image/png", "image/png", 1024)]
    [InlineData("Application/PDF", "application/pdf", AttachmentPolicy.MaxAttachmentBytes)]
    [InlineData("IMAGE/PNG", "image/png", AttachmentPolicy.MaxAttachmentBytes)]
    public void ValidAttachment_WithinLimitUnexpiredCleanAndAllowlisted_IsAllowed(
        string inputType,
        string expectedNormalizedType,
        long sizeBytes)
    {
        var clock = new FixedTimeProvider(Now);
        var expiresAt = Now.AddMinutes(10);
        var decision = AttachmentPolicy.Evaluate(
            ValidCandidate(
                reference: "private/tenant-a/att-01",
                contentType: inputType,
                sizeBytes: sizeBytes,
                expiresAt: expiresAt,
                scanVerdict: AttachmentScanVerdict.Clean),
            clock);

        Assert.True(decision.IsAllowed);
        Assert.False(decision.IsDenied);
        Assert.Equal(AttachmentPolicyOutcome.Allowed, decision.Outcome);
        Assert.Equal(AttachmentPolicyDenial.None, decision.Denial);
        Assert.Equal(ContentReference.Create("private/tenant-a/att-01"), decision.ValidatedReference);
        Assert.Equal(expectedNormalizedType, decision.NormalizedContentType);
        Assert.Equal(sizeBytes, decision.ValidatedSizeBytes);
        Assert.Equal(expiresAt, decision.ExpiresAt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-1024)]
    public void NonPositiveSize_IsDenied(long sizeBytes)
    {
        var decision = AttachmentPolicy.Evaluate(
            ValidCandidate(sizeBytes: sizeBytes),
            new FixedTimeProvider(Now));

        Assert.True(decision.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.NonPositiveSize, decision.Denial);
        Assert.Null(decision.ValidatedReference);
        Assert.Null(decision.ValidatedSizeBytes);
    }

    [Theory]
    [InlineData(AttachmentPolicy.MaxAttachmentBytes + 1)]
    [InlineData(2L * 1024 * 1024)]
    [InlineData(long.MaxValue)]
    public void SizeExceedingOneMib_IsDenied(long sizeBytes)
    {
        var decision = AttachmentPolicy.Evaluate(
            ValidCandidate(sizeBytes: sizeBytes),
            new FixedTimeProvider(Now));

        Assert.True(decision.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.SizeExceedsLimit, decision.Denial);
        Assert.Null(decision.ValidatedReference);
        Assert.Null(decision.ValidatedSizeBytes);
    }

    [Fact]
    public void ExpiredOrMissingExpiry_IsDenied()
    {
        var clock = new FixedTimeProvider(Now);

        var missingExpiry = AttachmentPolicy.Evaluate(
            new AttachmentCandidate("att-1", "application/pdf", 1024, null, AttachmentScanVerdict.Clean),
            clock);

        var atBoundary = AttachmentPolicy.Evaluate(
            ValidCandidate(expiresAt: Now),
            clock);

        var pastBoundary = AttachmentPolicy.Evaluate(
            ValidCandidate(expiresAt: Now.AddSeconds(-1)),
            clock);

        Assert.True(missingExpiry.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.MissingExpiry, missingExpiry.Denial);

        Assert.True(atBoundary.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.ExpiredReference, atBoundary.Denial);

        Assert.True(pastBoundary.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.ExpiredReference, pastBoundary.Denial);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("text/plain")]
    [InlineData("text/html")]
    [InlineData("application/octet-stream")]
    [InlineData("image/jpeg")]
    [InlineData("application/pdf; charset=utf-8")]
    [InlineData(" application/pdf")]
    [InlineData("application/pdf ")]
    public void DisallowedOrMalformedContentType_IsDenied(string? contentType)
    {
        var decision = AttachmentPolicy.Evaluate(
            ValidCandidate(contentType: contentType),
            new FixedTimeProvider(Now));

        Assert.True(decision.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.DisallowedContentType, decision.Denial);
        Assert.Null(decision.NormalizedContentType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" att-1")]
    [InlineData("att-1 ")]
    [InlineData("att 1")]
    [InlineData("att\n1")]
    [InlineData("att\01")]
    [InlineData("..\\secret\\att.pdf")]
    [InlineData("../secret/att.pdf")]
    [InlineData("att-1?token=leak")]
    [InlineData("att-1#frag")]
    public void MalformedReference_IsDenied(string? reference)
    {
        var decision = AttachmentPolicy.Evaluate(
            ValidCandidate(reference: reference),
            new FixedTimeProvider(Now));

        Assert.True(decision.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.MalformedReference, decision.Denial);
        Assert.Null(decision.ValidatedReference);
    }

    [Fact]
    public void OverLengthReference_IsDenied()
    {
        var overLength = new string('a', ContentReference.MaxLength + 1);
        var decision = AttachmentPolicy.Evaluate(
            ValidCandidate(reference: overLength),
            new FixedTimeProvider(Now));

        Assert.True(decision.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.MalformedReference, decision.Denial);
    }

    [Theory]
    [InlineData("https://cdn.example.com/file.pdf")]
    [InlineData("http://example.com/file.pdf")]
    [InlineData("ftp://files.example.com/file.pdf")]
    [InlineData("file:///var/tmp/file.pdf")]
    [InlineData("data:application/pdf;base64,JVBERi0=")]
    [InlineData("//cdn.example.com/file.pdf")]
    [InlineData("/var/attachments/file.pdf")]
    public void NonPrivateReference_IsDenied(string reference)
    {
        var decision = AttachmentPolicy.Evaluate(
            ValidCandidate(reference: reference),
            new FixedTimeProvider(Now));

        Assert.True(decision.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.NonPrivateReference, decision.Denial);
        Assert.Null(decision.ValidatedReference);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(AttachmentScanVerdict.Missing)]
    public void MissingScanVerdict_IsDenied(AttachmentScanVerdict? verdict)
    {
        var decision = AttachmentPolicy.Evaluate(
            ValidCandidate(scanVerdict: verdict),
            new FixedTimeProvider(Now));

        Assert.True(decision.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.MissingScanVerdict, decision.Denial);
        Assert.Null(decision.ValidatedReference);
    }

    [Theory]
    [InlineData(AttachmentScanVerdict.Pending)]
    [InlineData(AttachmentScanVerdict.Infected)]
    [InlineData(AttachmentScanVerdict.Failed)]
    public void NonCleanScanVerdict_IsDenied(AttachmentScanVerdict verdict)
    {
        var decision = AttachmentPolicy.Evaluate(
            ValidCandidate(scanVerdict: verdict),
            new FixedTimeProvider(Now));

        Assert.True(decision.IsDenied);
        Assert.Equal(AttachmentPolicyDenial.NonCleanScanVerdict, decision.Denial);
        Assert.Null(decision.ValidatedReference);
    }
}
