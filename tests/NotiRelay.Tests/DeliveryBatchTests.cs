using NotiRelay;
using Xunit;

public class DeliveryBatchTests
{
    private static readonly DateTime T0 = new(2026, 12, 31, 9, 0, 0, DateTimeKind.Utc);

    private static QueuedNotification Item(
        int minute, string title = "Ana", string text = "hello", string topic = "t", string priority = "high") =>
        new()
        {
            Id = minute.ToString(), Title = title, Message = text, Topic = topic, Priority = priority,
            CreatedAtUtc = T0.AddMinutes(minute)
        };

    [Fact]
    public void AFewWaiting_AreSentOneByOne()
    {
        QueuedNotification[] due = Enumerable.Range(0, DeliveryBatch.BacklogSize - 1).Select(i => Item(i)).ToArray();

        Assert.Same(due[0], Assert.Single(DeliveryBatch.Next(due, join: false)));
        Assert.Equal(due.Length, DeliveryBatch.Next(due, join: true).Count);
    }

    [Fact]
    public void OnlyTheSameTopicIsJoined()
    {
        QueuedNotification[] due = [Item(0), Item(1, topic: "other"), Item(2)];

        Assert.Equal(["0", "2"], DeliveryBatch.Next(due, join: true).Select(item => item.Id));
    }

    [Fact]
    public void ALongMessage_KeepsItsPlace_InsteadOfBeingSkipped()
    {
        QueuedNotification[] due = [Item(0), Item(1, text: new string('ș', 3000)), Item(2)];

        Assert.Equal(["0"], DeliveryBatch.Next(due, join: true).Select(item => item.Id));
        Assert.Equal(["1"], DeliveryBatch.Next(due[1..], join: true).Select(item => item.Id));
    }

    [Fact]
    public void Compose_NamesEachSender_AndUsesTheHighestPriority()
    {
        string time = T0.ToLocalTime().ToString("HH:mm");

        var (title, body, priority) = DeliveryBatch.Compose(
            [Item(0), Item(0, "Missed · Dan", "[today 08:10] hi", priority: "urgent")]);

        Assert.Equal("2 notifications", title);
        Assert.Equal($"{time} Ana: hello\nMissed · Dan: [today 08:10] hi", body);
        Assert.Equal("urgent", priority);
    }

    [Fact]
    public void Compose_KeepsTheTime_OfTextThatStartsWithABracket()
    {
        string time = T0.ToLocalTime().ToString("HH:mm");

        var (_, body, _) = DeliveryBatch.Compose([Item(0, text: "[Image]"), Item(0, "OUTLOOK", "[EXTERNAL] Offer")]);

        Assert.Equal($"{time} Ana: [Image]\n{time} OUTLOOK: [EXTERNAL] Offer", body);
    }

    [Fact]
    public void Compose_LeavesASingleNotificationUnchanged()
    {
        Assert.Equal(("Ana", "hello", "high"), DeliveryBatch.Compose([Item(0)]));
    }
}
