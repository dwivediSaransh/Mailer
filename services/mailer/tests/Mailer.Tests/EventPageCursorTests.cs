using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mailer.Application.Status;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0258: pure ordering and continuation cursor behavior on synthetic
/// local event data. Covers tied timestamps (including distinct UTC offsets), empty pages,
/// malformed cursor input, page limits, stable repeatability across input permutations, and
/// boundary continuity with no duplicate or omitted items.
/// </summary>
public sealed class EventPageCursorTests
{
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse(
        "2026-12-27T12:00:00Z",
        null,
        System.Globalization.DateTimeStyles.RoundtripKind);

    [Fact]
    public void Encode_And_Parse_RoundTrip_Normalizes_Offset_To_Utc()
    {
        var plusFiveThirty = new DateTimeOffset(2026, 12, 27, 17, 30, 0, TimeSpan.FromHours(5.5));
        var utcSameInstant = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

        EventPageCursor original = EventPageCursor.Create(plusFiveThirty, "evt_001");
        string token = original.Encode();
        EventPageCursor parsed = EventPageCursor.Parse(token);

        Assert.Equal(utcSameInstant, parsed.Timestamp);
        Assert.Equal("evt_001", parsed.EventId);
        Assert.Equal(0, original.CompareTo(parsed));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-valid-token!")]
    [InlineData("abc")] // invalid base64url length mod 4 == 3? actually mod 4 == 3 is padded, 'a' is invalid length 1
    [InlineData("a")]
    public void TryParse_Rejects_Malformed_Or_Empty_Tokens(string? token)
    {
        Assert.False(EventPageCursor.TryParse(token, out EventPageCursor? parsed));
        Assert.Null(parsed);
        Assert.Throws<ArgumentException>(() => EventPageCursor.Parse(token!));
    }

    [Theory]
    [InlineData("v2|639024336000000000|evt_001")]
    [InlineData("v1|not_ticks|evt_001")]
    [InlineData("v1|0|evt_001")]
    [InlineData("v1|-5|evt_001")]
    [InlineData("v1|639024336000000000|")]
    [InlineData("v1|639024336000000000|   ")]
    [InlineData("v1|639024336000000000| evt_001")]
    [InlineData("v1|639024336000000000")]
    [InlineData("missing_separators")]
    public void TryParse_Rejects_Corrupted_Payloads(string payload)
    {
        string token = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        Assert.False(EventPageCursor.TryParse(token, out EventPageCursor? parsed));
        Assert.Null(parsed);
        Assert.Throws<ArgumentException>(() => EventPageCursor.Parse(token));
    }

    [Fact]
    public void TryParse_Rejects_Unpadded_Standard_Base64_Characters()
    {
        string payload = $"v1|{BaseTime.UtcTicks}|evt+with/chars=";
        string standardBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));

        // Standard base64 with '+'/'/'/'=' must not be accepted as a valid opaque URL-safe cursor.
        Assert.False(EventPageCursor.TryParse(standardBase64, out _));
    }

    [Fact]
    public void Paginate_Throws_For_Malformed_Cursor_Token()
    {
        DeliveryEvent[] events = [MakeEvent("evt_001", BaseTime)];

        Assert.Throws<ArgumentException>(() =>
            EventPageCursor.Paginate(events, cursorToken: string.Empty, limit: 10));

        Assert.Throws<ArgumentException>(() =>
            EventPageCursor.Paginate(events, cursorToken: "corrupt_token", limit: 10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(EventPageCursor.MaxPageSize + 1)]
    public void Paginate_Rejects_Out_Of_Range_Page_Limits(int invalidLimit)
    {
        DeliveryEvent[] events = [MakeEvent("evt_001", BaseTime)];

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EventPageCursor.Paginate(events, limit: invalidLimit));
    }

    [Fact]
    public void Paginate_Uses_Default_Page_Limit_When_Omitted_And_Allows_Max()
    {
        List<DeliveryEvent> events = Enumerable.Range(1, EventPageCursor.DefaultPageSize + 5)
            .Select(i => MakeEvent($"evt_{i:D3}", BaseTime.AddSeconds(i)))
            .ToList();

        EventPage<DeliveryEvent> defaultPage = EventPageCursor.Paginate(events);
        Assert.Equal(EventPageCursor.DefaultPageSize, defaultPage.Limit);
        Assert.Equal(EventPageCursor.DefaultPageSize, defaultPage.Items.Count);
        Assert.True(defaultPage.HasMore);
        Assert.NotNull(defaultPage.NextCursor);

        EventPage<DeliveryEvent> maxPage = EventPageCursor.Paginate(events, limit: EventPageCursor.MaxPageSize);
        Assert.Equal(EventPageCursor.MaxPageSize, maxPage.Limit);
        Assert.Equal(events.Count, maxPage.Items.Count);
        Assert.False(maxPage.HasMore);
        Assert.Null(maxPage.NextCursor);
    }

    [Fact]
    public void Paginate_Returns_Empty_Page_For_Empty_Input_Or_Cursor_Past_End()
    {
        EventPage<DeliveryEvent> empty = EventPageCursor.Paginate(Array.Empty<DeliveryEvent>(), limit: 10);
        Assert.Empty(empty.Items);
        Assert.False(empty.HasMore);
        Assert.Null(empty.NextCursor);
        Assert.Equal(10, empty.Limit);

        DeliveryEvent only = MakeEvent("evt_001", BaseTime);
        string endCursor = EventPageCursor.FromEvent(only).Encode();

        EventPage<DeliveryEvent> pastEnd = EventPageCursor.Paginate([only], cursorToken: endCursor, limit: 10);
        Assert.Empty(pastEnd.Items);
        Assert.False(pastEnd.HasMore);
        Assert.Null(pastEnd.NextCursor);
    }

    [Fact]
    public void Paginate_Orders_Tied_Timestamps_Deterministically_With_No_Duplicates_Or_Omissions()
    {
        // All 5 events share the exact same UTC instant, with mixed offsets and reversed input order.
        var offsetPlusTwo = BaseTime.ToOffset(TimeSpan.FromHours(2));
        var offsetMinusFour = BaseTime.ToOffset(TimeSpan.FromHours(-4));

        DeliveryEvent[] shuffled =
        [
            MakeEvent("evt_05", offsetPlusTwo),
            MakeEvent("evt_02", BaseTime),
            MakeEvent("evt_04", offsetMinusFour),
            MakeEvent("evt_01", offsetPlusTwo),
            MakeEvent("evt_03", BaseTime)
        ];

        List<string> collected = [];
        string? cursor = null;
        int pageCount = 0;

        do
        {
            EventPage<DeliveryEvent> page = EventPageCursor.Paginate(shuffled, cursor, limit: 2);
            pageCount++;
            collected.AddRange(page.Items.Select(e => e.EventId));
            cursor = page.NextCursor;

            if (page.HasMore)
            {
                Assert.NotNull(cursor);
            }
            else
            {
                Assert.Null(cursor);
            }
        }
        while (cursor is not null);

        Assert.Equal(3, pageCount);
        Assert.Equal(["evt_01", "evt_02", "evt_03", "evt_04", "evt_05"], collected);
    }

    [Fact]
    public void Paginate_Exact_Boundary_Sets_HasMore_False_And_Null_NextCursor()
    {
        DeliveryEvent[] events =
        [
            MakeEvent("evt_a", BaseTime),
            MakeEvent("evt_b", BaseTime.AddSeconds(1)),
            MakeEvent("evt_c", BaseTime.AddSeconds(2)),
            MakeEvent("evt_d", BaseTime.AddSeconds(3))
        ];

        EventPage<DeliveryEvent> page1 = EventPageCursor.Paginate(events, limit: 2);
        Assert.Equal(["evt_a", "evt_b"], page1.Items.Select(e => e.EventId));
        Assert.True(page1.HasMore);
        Assert.NotNull(page1.NextCursor);

        EventPage<DeliveryEvent> page2 = EventPageCursor.Paginate(events, page1.NextCursor, limit: 2);
        Assert.Equal(["evt_c", "evt_d"], page2.Items.Select(e => e.EventId));
        Assert.False(page2.HasMore);
        Assert.Null(page2.NextCursor);
    }

    [Fact]
    public void Paginate_Is_Stably_Repeatable_Across_Input_Permutations_And_Repeated_Calls()
    {
        DeliveryEvent[] forward =
        [
            MakeEvent("evt_b", BaseTime),
            MakeEvent("evt_a", BaseTime),
            MakeEvent("evt_c", BaseTime.AddSeconds(5)),
            MakeEvent("evt_d", BaseTime.AddSeconds(5)),
            MakeEvent("evt_e", BaseTime.AddSeconds(10))
        ];

        DeliveryEvent[] reversed = forward.Reverse().ToArray();

        List<string> firstRun = DrainAll(forward, limit: 2);
        List<string> secondRun = DrainAll(forward, limit: 2);
        List<string> reversedInputRun = DrainAll(reversed, limit: 2);

        string[] expected = ["evt_a", "evt_b", "evt_c", "evt_d", "evt_e"];
        Assert.Equal(expected, firstRun);
        Assert.Equal(expected, secondRun);
        Assert.Equal(expected, reversedInputRun);
    }

    [Fact]
    public void Paginate_Rejects_Duplicate_Event_Identifiers()
    {
        DeliveryEvent[] duplicateIds =
        [
            MakeEvent("evt_dup", BaseTime),
            MakeEvent("evt_dup", BaseTime.AddSeconds(1))
        ];

        Assert.Throws<ArgumentException>(() =>
            EventPageCursor.Paginate(duplicateIds, limit: 10));
    }

    private static List<string> DrainAll(IReadOnlyList<DeliveryEvent> events, int limit)
    {
        List<string> ids = [];
        string? cursor = null;

        do
        {
            EventPage<DeliveryEvent> page = EventPageCursor.Paginate(events, cursor, limit);
            ids.AddRange(page.Items.Select(e => e.EventId));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return ids;
    }

    private static DeliveryEvent MakeEvent(string eventId, DateTimeOffset occurredAt)
    {
        return new DeliveryEvent
        {
            EventId = eventId,
            TenantId = "tenant_fixture",
            MessageId = "message_fixture",
            RecipientId = "rcp_fixture",
            AttemptId = "atm_fixture",
            RouteVersionId = "route_v1",
            Type = DeliveryEventType.AcceptedByTransport,
            OccurredAt = occurredAt,
            ObservedAt = occurredAt.AddSeconds(1),
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = "mailer_worker",
            SourceEventId = $"src_{eventId}",
            Quarantined = false
        };
    }
}
