using NotiRelay;
using Xunit;

public class SendingGateTests
{
    [Fact]
    public void Gate_StartsOpen_AndClosesUntilOpenedAgain()
    {
        var gate = new SendingGate();
        Assert.True(gate.IsOpen);

        gate.Close();
        gate.Close();
        Assert.False(gate.IsOpen);

        gate.Open();
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public async Task WaitUntilOpen_IgnoresAnEarlierOpen_AndWakesOnTheNext()
    {
        var gate = new SendingGate();
        gate.Open();
        gate.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        Task wait = gate.WaitUntilOpenAsync(timeout.Token);
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);

        gate.Open();
        await wait;
    }

    [Fact]
    public void Debounce_IgnoresASecondClickInsideTheWindow()
    {
        var debounce = new ActionDebounce(TimeSpan.FromMilliseconds(700));
        var t0 = new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc);

        Assert.True(debounce.TryAccept(t0));
        Assert.False(debounce.TryAccept(t0.AddMilliseconds(250)));
        Assert.True(debounce.TryAccept(t0.AddMilliseconds(1000)));
    }
}
