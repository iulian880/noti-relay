using NotiRelay;
using Xunit;

/// <summary>The real calendar watcher against a stand-in for Outlook, one 15 s tick at a time.</summary>
public sealed class CalendarWatcherTests : IDisposable
{
    private sealed class FakeOutlook : ICalendarSource
    {
        public List<CalendarMeeting> Meetings { get; } = [];
        public bool Open { get; set; } = true;
        public bool CanFingerprint { get; set; } = true;
        public int Checks { get; private set; }
        public int FullReads { get; private set; }

        public string UnavailableReason => Open ? "" : "Outlook is not open.";

        public string? ReadFingerprint()
        {
            Checks++;
            if (!CanFingerprint)
                throw new InvalidOperationException("not supported");
            return Open ? string.Join('|', Meetings) : null;
        }

        public IReadOnlyList<CalendarMeeting>? ReadMeetings(DateTime fromLocal, DateTime toLocal)
        {
            FullReads++;
            return Open ? Meetings.Where(m => m.EndLocal > fromLocal && m.StartLocal < toLocal).ToList() : null;
        }
    }

    // Before 08:45, so the agenda does not interfere.
    private static readonly DateTime Morning = new(2026, 12, 30, 7, 0, 0);

    private readonly TempFolder _folder = new();
    private readonly FakeOutlook _outlook = new();
    private readonly DeliveryQueue _queue;
    private readonly CalendarWatcher _watcher;
    private DateTime _now = Morning;

    public CalendarWatcherTests()
    {
        _queue = new DeliveryQueue(_folder.Path, new PlainProtection());
        _watcher = new CalendarWatcher(_folder.Path, _outlook, _queue, () => "topic", _ => { });
    }

    public void Dispose() => _folder.Dispose();

    private async Task Run(TimeSpan time)
    {
        for (DateTime end = _now + time; _now < end; _now += TimeSpan.FromSeconds(15))
            await _watcher.ScanOnceAsync(_now);
    }

    private static CalendarMeeting Meeting(string key, DateTime start) =>
        new(key, "Subject " + key, start, start.AddMinutes(30), "");

    private string[] Queued() => _queue.GetPendingSnapshotAsync().Result.Ids
        .Select(id => string.Join(':', id.Split(':').Take(3))).ToArray();

    [Fact]
    public async Task UnchangedCalendar_IsReadInFull_OnlyEveryTenMinutes()
    {
        _outlook.Meetings.Add(Meeting("a", Morning.AddHours(5)));

        await Run(TimeSpan.FromHours(1));

        // Before: a full read every 15 s, 240 an hour.
        Assert.InRange(_outlook.FullReads, 6, 7);
        Assert.InRange(_outlook.Checks, 110, 121);
        Assert.Empty(Queued());
    }

    [Fact]
    public async Task NewMeeting_IsReportedWithinHalfAMinute()
    {
        _outlook.Meetings.Add(Meeting("a", Morning.AddHours(5)));
        await Run(TimeSpan.FromMinutes(3));

        _outlook.Meetings.Add(Meeting("b", Morning.AddHours(6)));
        await Run(TimeSpan.FromSeconds(45));

        Assert.Equal(["cal:Added:b"], Queued());
    }

    [Fact]
    public async Task Reminder_ComesTenMinutesBefore_WithoutAskingOutlookForIt()
    {
        _outlook.Meetings.Add(Meeting("a", Morning.AddMinutes(14)));

        await Run(TimeSpan.FromMinutes(3.75));
        Assert.Empty(Queued());
        await Run(TimeSpan.FromSeconds(30));

        Assert.Equal(["cal:reminder:a@202612300714"], Queued());
        Assert.Equal(1, _outlook.FullReads);
    }

    [Fact]
    public async Task WithoutTheCheapCheck_ItStillWorks_ReadingEveryTwoMinutes()
    {
        _outlook.CanFingerprint = false;
        _outlook.Meetings.Add(Meeting("a", Morning.AddHours(5)));
        await Run(TimeSpan.FromMinutes(20));
        Assert.InRange(_outlook.FullReads, 9, 11);

        _outlook.Meetings.Add(Meeting("b", Morning.AddHours(6)));
        await Run(TimeSpan.FromMinutes(2.5));

        Assert.Equal(["cal:Added:b"], Queued());
    }

    [Fact]
    public async Task OutlookClosingAndReopening_ReportsNothingTwice()
    {
        _outlook.Meetings.Add(Meeting("a", Morning.AddHours(5)));
        await Run(TimeSpan.FromMinutes(1));

        _outlook.Open = false;
        await Run(TimeSpan.FromMinutes(5));
        _outlook.Open = true;
        CalendarMeeting kept = _outlook.Meetings[0];
        _outlook.Meetings.Clear();
        await Run(TimeSpan.FromMinutes(1));
        _outlook.Meetings.Add(kept);
        await Run(TimeSpan.FromMinutes(1));

        Assert.Empty(Queued());
    }

    [Fact]
    public async Task TheNextDay_OpensANewWindow_WithoutCallingItsMeetingsNew()
    {
        _outlook.Meetings.Add(Meeting("a", Morning.AddHours(5)));
        _outlook.Meetings.Add(Meeting("edge", Morning.Date.AddDays(7).AddHours(10)));
        _now = Morning.Date.AddHours(23).AddMinutes(55);
        await Run(TimeSpan.FromMinutes(10));

        Assert.Empty(Queued());
        Assert.Equal(2, _outlook.FullReads);
    }

    [Fact]
    public async Task TurningTheClockBack_DoesNotStopTheChecks()
    {
        _outlook.Meetings.Add(Meeting("a", Morning.AddHours(5)));
        await Run(TimeSpan.FromMinutes(1));
        int checks = _outlook.Checks;

        _now -= TimeSpan.FromHours(1);
        await Run(TimeSpan.FromMinutes(1));

        Assert.True(_outlook.Checks > checks);
    }
}
