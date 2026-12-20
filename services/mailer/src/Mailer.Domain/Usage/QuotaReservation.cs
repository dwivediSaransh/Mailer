using System;

using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Usage;

/// <summary>
/// Outcome of a bounded quota reservation. <see cref="Granted"/> means the units were consumed
/// once by the returned reservation; <see cref="Duplicate"/> means the dedupe key already
/// resolved to an existing reservation and nothing new was consumed; <see cref="Denied"/> means
/// the scope's limit could not absorb the request and no reservation or counter change exists.
/// </summary>
public enum QuotaReservationDecision
{
    Granted,
    Duplicate,
    Denied
}

/// <summary>
/// Result of a quota reservation attempt: the reservation id and units when granted or already
/// deduped, the counter values after the attempt and the decision. A denial carries
/// <see cref="QuotaReservation.ReservationId"/> as the default id and zero reserved units, with
/// the observed used/limit values so the caller can map it to 429 without another query.
/// </summary>
public sealed record QuotaReservationResult(
    Guid ReservationId,
    string ReservationKey,
    int ReservedUnits,
    int UsedUnits,
    int QuotaLimit,
    QuotaReservationDecision Decision)
{
    public bool IsGranted => Decision == QuotaReservationDecision.Granted;

    public bool IsDuplicate => Decision == QuotaReservationDecision.Duplicate;

    public bool IsDenied => Decision == QuotaReservationDecision.Denied;
}

/// <summary>
/// One consumption of quota in a tenancy scope. The row identity is opaque and the scoped
/// reservation key is unique, so a retry with the same key resolves to the same reservation
/// instead of consuming the quota twice. The domain validates the immutable facts; persistence
/// stores exactly these values plus the counter increment in one transaction.
/// </summary>
public sealed record QuotaReservation(
    Guid Id,
    Scope Scope,
    string ReservationKey,
    int Units,
    DateTimeOffset CreatedAt)
{
    public const int MaxKeyLength = 255;

    /// <summary>Builds a reservation after validating every invariant.</summary>
    public static QuotaReservation Create(
        Guid id,
        Scope scope,
        string reservationKey,
        int units,
        DateTimeOffset createdAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A quota reservation requires a non-empty identity.", nameof(id));
        }

        if (scope == default)
        {
            throw new ArgumentException("A quota reservation requires a non-default tenancy scope.", nameof(scope));
        }

        if (string.IsNullOrEmpty(reservationKey))
        {
            throw new ArgumentException("A quota reservation key must not be empty.", nameof(reservationKey));
        }

        if (reservationKey.Length > MaxKeyLength)
        {
            throw new ArgumentException(
                $"A quota reservation key must not exceed {MaxKeyLength} characters.",
                nameof(reservationKey));
        }

        if (reservationKey != reservationKey.Trim())
        {
            throw new ArgumentException(
                "A quota reservation key must not have leading or trailing whitespace.",
                nameof(reservationKey));
        }

        foreach (var character in reservationKey)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                throw new ArgumentException(
                    "A quota reservation key must not contain whitespace or control characters.",
                    nameof(reservationKey));
            }
        }

        if (units <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(units), units, "A quota reservation must be positive.");
        }

        if (createdAt == default)
        {
            throw new ArgumentException("A quota reservation requires an observation time.", nameof(createdAt));
        }

        return new QuotaReservation(id, scope, reservationKey, units, createdAt);
    }
}