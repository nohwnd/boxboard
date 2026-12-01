using Boxboard.Models;
using Boxboard.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Boxboard.Tests;

[TestClass]
public sealed class MonitorFailoverTests
{
    private static readonly PixelRect PrimaryArea = new(0, 0, 2560, 1400);
    private static readonly MonitorInfo Primary = new("internal", 1, PrimaryArea,
        PrimaryArea, true) { IsBuiltIn = true };
    private static readonly MonitorInfo External = new("external", 2, new(2560, 0, 1920, 1080),
        new(2560, 0, 1920, 1040), false) { IsBuiltIn = false };

    [TestMethod]
    public void Destination_UsesCurrentPrimaryOnlyWhilePinnedMonitorIsDisconnected()
    {
        var key = new LayoutKey(Guid.NewGuid(), External.Id);
        Assert.IsNull(MonitorFailover.Destination([Primary, External], key));
        Assert.AreEqual(Primary, MonitorFailover.Destination([Primary], key));
        Assert.AreEqual(Primary, MonitorFailover.Destination(
            [Primary, External with { Available = false }], key));
        Assert.IsNull(MonitorFailover.Destination([Primary], new(key.DesktopId, Primary.Id)));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            MonitorFailover.Destination([], key));
    }

    [TestMethod]
    public void Tile_ShowsAllClientsWithoutOverlapsOnThePrimaryMonitor()
    {
        for (int count = 1; count <= 12; count++)
        {
            var bounds = MonitorFailover.Tile(PrimaryArea, count);
            Assert.HasCount(count, bounds);
            Assert.IsTrue(bounds.All(rect => PrimaryArea.Contains(rect) &&
                rect.Width >= 100 && rect.Height >= 100));
            for (int left = 0; left < count; left++)
                for (int right = left + 1; right < count; right++)
                {
                    var a = bounds[left];
                    var b = bounds[right];
                    Assert.IsTrue(a.X + a.Width <= b.X || b.X + b.Width <= a.X ||
                        a.Y + a.Height <= b.Y || b.Y + b.Height <= a.Y);
                }

        }
        Assert.AreEqual(PrimaryArea, MonitorFailover.Tile(PrimaryArea, 1)[0]);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => MonitorFailover.Tile(PrimaryArea, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            MonitorFailover.Tile(new(0, 0, 90, 90), 2));
    }

    [TestMethod]
    public void Combine_TemporarilyTilesTwoLayoutsWithoutChangingSavedPinsOrAssignments()
    {
        var desktop = Guid.NewGuid();
        var laptop = new LayoutKey(desktop, Primary.Id);
        var dock = new LayoutKey(desktop, External.Id);
        var laptopSlots = Enumerable.Range(1, 4)
            .Select(index => new SlotAssignment(Guid.NewGuid(), index, $"laptop-{index}")).ToArray();
        var dockSlots = Enumerable.Range(1, 2)
            .Select(index => new SlotAssignment(Guid.NewGuid(), index, $"external-{index}")).ToArray();
        var six = MonitorFailover.Combine(PrimaryArea,
            [(laptop, laptopSlots), (dock, dockSlots)]);
        Assert.HasCount(6, six);
        Assert.IsTrue(six.Take(4).All(item => item.Key == laptop));
        Assert.IsTrue(six.Skip(4).All(item => item.Key == dock));
        Assert.IsTrue(six.All(item => PrimaryArea.Contains(item.Bounds)));
        Assert.AreEqual(External.Id, dock.MonitorId);
        CollectionAssert.AreEqual(dockSlots,
            six.Where(item => item.Key == dock).Select(item => item.Slot).ToArray());

        Assert.IsNull(MonitorFailover.Destination([Primary, External], dock));
        var restoredLaptop = WindowLayoutGeometry.Divide(PrimaryArea, WindowLayoutMode.Quadrants);
        var restoredDock = WindowLayoutGeometry.Divide(External.WorkArea, WindowLayoutMode.SideBySide);
        Assert.HasCount(4, restoredLaptop);
        Assert.HasCount(2, restoredDock);
        Assert.AreNotEqual(six[4].Bounds, restoredDock[0]);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Windows(Guid desktop) : ISessionWindows
    {
        public BoardEnvironment Environment { get; set; } =
            new(desktop, true, true, PrimaryArea);
        public List<SessionWindow> Items { get; } = [];
        public List<string> Operations { get; } = [];
        public BoardEnvironment GetEnvironment() => Environment;
        public IReadOnlyList<SessionWindow> Enumerate() => Items.ToArray();
        public int CountVisibleTopLevelWindows(WindowIdentity identity) => 1;
        public Task CloseReconnectPromptAsync(SessionWindow window, CancellationToken ct) =>
            throw new AssertFailedException("No reconnect prompt is expected.");
        public PixelRect GetVisibleBounds(SessionWindow window) => window.Bounds;
        public Task PlaceAsync(SessionWindow window, PixelRect bounds, CancellationToken ct)
        {
            Operations.Add("place");
            Items[Items.FindIndex(item => item.Identity == window.Identity)] = window with { Bounds = bounds };
            return Task.CompletedTask;
        }
    }

    [TestMethod]
    public async Task DisconnectedExternal_KeepOnLaunchesOnInactiveDesktopAndTilesWithPrimaryThenRestoresPin()
    {
        var desktop = Guid.NewGuid();
        var otherDesktop = Guid.NewGuid();
        var externalKey = new LayoutKey(desktop, External.Id);
        var primaryKey = new LayoutKey(desktop, Primary.Id);
        var externalMachine = DemoData.Machines()[0];
        var primaryMachine = DemoData.Machines()[1];
        var externalSlot = new SlotAssignment(Guid.NewGuid(), 1, externalMachine.UniqueId);
        var primarySlot = new SlotAssignment(Guid.NewGuid(), 2, primaryMachine.UniqueId);
        IReadOnlyList<MonitorInfo> monitors = [Primary];
        var windows = new Windows(otherDesktop);
        var primaryWindow = new SessionWindow(new(1, 11, 100), primaryMachine.OriginalName,
            desktop, new(2500, 0, 600, 400), false, false, false);
        windows.Items.Add(primaryWindow);
        var clock = new Clock();
        int launches = 0;
        var area = () => MonitorFailover.Destination(monitors, externalKey)?.WorkArea ?? External.WorkArea;
        var target = new TargetSessionWindows(windows, desktop, area,
            () => windows.Environment.DesktopId,
            (window, bounds, ct) => windows.PlaceAsync(window, bounds, ct));
        using var sessions = new SessionCoordinator(target,
            (_, _) => Task.FromResult(new Uri("ms-cloudpc:connect?cpcid=synthetic")),
            _ => launches++, clock,
            (window, _, destination) =>
            {
                windows.Operations.Add("move");
                windows.Items[windows.Items.FindIndex(item => item.Identity == window.Identity)] =
                    window with { DesktopId = destination };
            });
        using var keep = new KeepConnectedController(target, sessions, clock);
        var placements = MonitorFailover.Combine(PrimaryArea,
            [(primaryKey, [primarySlot]), (externalKey, [externalSlot])]);
        var primaryBounds = placements.Single(item => item.Slot.Id == primarySlot.Id).Bounds;
        var externalBounds = placements.Single(item => item.Slot.Id == externalSlot.Id).Bounds;
        Assert.IsTrue(PrimaryArea.Contains(primaryBounds));
        Assert.IsTrue(PrimaryArea.Contains(externalBounds));
        Assert.AreNotEqual(primaryBounds, externalBounds);
        Assert.IsFalse(target.GetEnvironment().IsCurrentDesktop);
        Assert.IsTrue(MonitorFailover.CanStartOnPrimary(monitors, externalKey,
            target.GetEnvironment(), desktopAvailable: true, topologyPending: false));

        var primaryTarget = new TargetSessionWindows(windows, desktop, () => PrimaryArea,
            () => windows.Environment.DesktopId,
            (window, bounds, ct) => windows.PlaceAsync(window, bounds, ct));
        using var primarySessions = new SessionCoordinator(primaryTarget,
            (_, _) => throw new AssertFailedException("Primary client already exists."),
            _ => throw new AssertFailedException("Primary client must not be launched."));
        primarySessions.BindExisting([(primarySlot, primaryMachine)], DemoData.Machines());
        primarySessions.InvalidatePlacements();
        primarySessions.Observe();
        await primarySessions.ArrangeAsync(primarySlot, primaryMachine, true, primaryBounds);
        Assert.AreEqual(primaryBounds, windows.Items.Single(item => item.Identity == primaryWindow.Identity).Bounds);

        var assignments = new[] { (externalSlot, externalMachine) };
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: true);
        clock.Now += TimeSpan.FromSeconds(3);
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: true);
        Assert.AreEqual(1, launches);
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: true);
        Assert.AreEqual(1, launches);

        var launched = new SessionWindow(new(2, 22, 200), externalMachine.OriginalName,
            otherDesktop, new(3000, 0, 650, 400), false, false, false);
        windows.Items.Add(launched);
        sessions.Observe();
        await sessions.ArrangeAsync(externalSlot, externalMachine, true, externalBounds);
        CollectionAssert.AreEqual(new[] { "move", "place" }, windows.Operations.TakeLast(2).ToArray());
        Assert.AreEqual(desktop, windows.Items.Single(item => item.Identity == launched.Identity).DesktopId);
        Assert.AreEqual(externalBounds, windows.Items.Single(item => item.Identity == launched.Identity).Bounds);
        Assert.AreEqual(primaryBounds, windows.Items.Single(item => item.Identity == primaryWindow.Identity).Bounds);
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: true);
        Assert.AreEqual(1, launches);

        windows.Environment = windows.Environment with { CanInteract = false };
        sessions.Observe();
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: true);
        windows.Environment = windows.Environment with { CanInteract = true };
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: true);
        Assert.AreEqual(1, launches);

        monitors = [Primary, External];
        Assert.IsFalse(MonitorFailover.CanStartOnPrimary(monitors, externalKey,
            target.GetEnvironment(), desktopAvailable: true, topologyPending: false));
        sessions.InvalidatePlacements();
        sessions.Observe();
        var restored = WindowLayoutGeometry.Divide(External.WorkArea, WindowLayoutMode.Quadrants)[0];
        await sessions.ArrangeAsync(externalSlot, externalMachine, true, restored);
        Assert.AreEqual(restored, windows.Items.Single(item => item.Identity == launched.Identity).Bounds);
        Assert.AreEqual(External.Id, externalKey.MonitorId);
        Assert.AreEqual(externalMachine.UniqueId, externalSlot.MachineId);
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: true);
        Assert.AreEqual(1, launches);
    }

    [TestMethod]
    public async Task FallbackStartup_RespectsKeepOffLockAndMissingDesktop()
    {
        var desktop = Guid.NewGuid();
        var key = new LayoutKey(desktop, External.Id);
        var machine = DemoData.Machines()[0];
        var slot = new SlotAssignment(Guid.NewGuid(), 1, machine.UniqueId);
        var windows = new Windows(desktop);
        var clock = new Clock();
        int launches = 0;
        var target = new TargetSessionWindows(windows, desktop, () => PrimaryArea,
            () => windows.Environment.DesktopId,
            (window, bounds, ct) => windows.PlaceAsync(window, bounds, ct));
        using var sessions = new SessionCoordinator(target,
            (_, _) => Task.FromResult(new Uri("ms-cloudpc:connect?cpcid=synthetic")),
            _ => launches++, clock, (_, _, _) => { });
        using var keep = new KeepConnectedController(target, sessions, clock);
        var assignments = new[] { (slot, machine) };

        Assert.IsFalse(MonitorFailover.CanStartOnPrimary([Primary], key,
            target.GetEnvironment(), desktopAvailable: false, topologyPending: false));
        Assert.IsFalse(MonitorFailover.CanStartOnPrimary([Primary], key,
            target.GetEnvironment(), desktopAvailable: true, topologyPending: true));
        Assert.IsFalse(MonitorFailover.CanStartOnPrimary([Primary, External], key,
            target.GetEnvironment(), desktopAvailable: true, topologyPending: false));
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: false);
        clock.Now += TimeSpan.FromMinutes(1);
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: false);
        Assert.AreEqual(0, launches);

        windows.Environment = windows.Environment with { CanInteract = false };
        Assert.IsFalse(MonitorFailover.CanStartOnPrimary([Primary], key,
            target.GetEnvironment(), desktopAvailable: true, topologyPending: false));
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: true);
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.AreEqual(0, launches);
        windows.Environment = windows.Environment with { CanInteract = true };
        Assert.IsTrue(MonitorFailover.CanStartOnPrimary([Primary], key,
            target.GetEnvironment(), desktopAvailable: true, topologyPending: false));
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: true);
        Assert.AreEqual(0, launches);
        clock.Now += TimeSpan.FromSeconds(3);
        await keep.TickAsync(assignments, DemoData.Machines(), enabled: true);
        Assert.AreEqual(1, launches);
    }
}
