using LocalFileIntelligence.WindowsService.Ipc;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class RootSettlementGateTests
{
    [Fact]
    public async Task EarlierUndecodedFrameKeepsLaterRootRequestBehindItsSettlement()
    {
        using RootSettlementGate gate = new(TimeProvider.System);
        using RootSettlementTicket earlierFrame = gate.Register();
        using RootSettlementTicket laterFrame = gate.Register();

        Task<bool> laterEntered = laterFrame.EnterAsync(AdmissionBudget, CancellationToken.None);
        Assert.False(laterEntered.IsCompleted);

        Assert.True(await earlierFrame.EnterAsync(AdmissionBudget, CancellationToken.None));
        Assert.False(laterEntered.IsCompleted);

        earlierFrame.Dispose();

        Assert.True(await laterEntered.WaitAsync(TimeSpan.FromSeconds(1)));
        laterFrame.Dispose();
    }

    [Fact]
    public async Task NonRootFrameCanReleaseItsReservationWithoutBlockingLaterRootRequest()
    {
        using RootSettlementGate gate = new(TimeProvider.System);
        using RootSettlementTicket nonRootFrame = gate.Register();
        using RootSettlementTicket rootFrame = gate.Register();

        Task<bool> rootEntered = rootFrame.EnterAsync(AdmissionBudget, CancellationToken.None);
        nonRootFrame.Dispose();

        Assert.True(await rootEntered.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    private static TimeSpan AdmissionBudget() => TimeSpan.FromSeconds(5);
}
