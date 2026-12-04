using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using BlackMaple.MachineFramework;
using MazakMachineInterface;
using NSubstitute;

namespace BlackMaple.FMSInsight.Mazak.Tests;

public sealed partial class MazakAcquisitionSpec
{
  [Test]
  [Arguments(false, Categories = ["continuing"])]
  [Arguments(true, Categories = ["restart"])]
  public async Task TrailingVisitNeedsAFreshScanAfterItsLastFileArrives(bool restart)
  {
    var quiet = TimeSpan.FromSeconds(15);
    using var cell = new Cell(
      new MazakConfig
      {
        DBType = MazakDbType.MazakSmooth,
        LoadStationNumbers = [101, 102],
        TrailingLoadUnloadQuietPeriods = ImmutableDictionary<int, TimeSpan>.Empty.Add(101, quiet),
        CanQuarantineMissingMaterial = _ => false,
      }
    );
    var repository = cell.Repository;
    var unload = cell.Start with { Code = LogCode.UnloadEnd, FixedQuantity = 3 };
    var load = unload with { Code = LogCode.LoadEnd, ForeignID = "LG20261105-115800-002.csv" };
    var previousLoad = load with
    {
      ForeignID = "LG20261105-115600-001.csv",
      TimeUTC = unload.TimeUTC.AddMinutes(-2),
    };
    var boundary = previousLoad with
    {
      ForeignID = "LG20261105-115601-001.csv",
      Code = LogCode.PalletMoveComplete,
      FromPosition = "LS011",
      TargetPosition = "S011",
    };
    cell.Data = cell.Data with { Logs = [previousLoad, boundary] };
    cell.Sync.CalculateCellState(repository);
    var beforeVisit = cell.Sync.CaptureLogWatermark(repository);
    await Assert.That(beforeVisit).IsEqualTo(boundary.ForeignID);
    var original = repository.MostRecentLogEntryForForeignID(previousLoad.ForeignID).Material;

    // Elapsed time without any visible file contributes no quiet period.
    cell.Data = cell.Data with { Logs = [] };
    cell.Sync.CalculateCellState(repository);
    cell.Clock.Now += quiet;
    cell.Data = cell.Data with { Logs = [unload] };
    var firstScan = cell.Sync.AcquireCellState(beforeVisit);
    await Assert
      .That(cell.Sync.ReconcileCellState(repository, firstScan).CommittedLogWatermark)
      .IsEqualTo(beforeVisit);
    cell.Clock.Now += quiet;
    await Assert
      .That(cell.Sync.ReconcileCellState(repository, firstScan).CommittedLogWatermark)
      .IsEqualTo(beforeVisit);

    cell.Data = cell.Data with { Logs = [unload, load] };
    await Assert
      .That(cell.Sync.CalculateCellState(repository).PalletWithUnprocessedUnloads)
      .IsEqualTo(1);
    await Assert.That(cell.Sync.CaptureLogWatermark(repository)).IsEqualTo(beforeVisit);

    // A scan that spans the deadline began too early to confirm the completed interval.
    cell.Clock.Now += quiet - TimeSpan.FromSeconds(1);
    cell.BeforeRead = () => cell.Clock.Now += TimeSpan.FromSeconds(2);
    await Assert
      .That(cell.Sync.CalculateCellState(repository).StoppedBecauseRecentLogEvent)
      .IsTrue();
    cell.BeforeRead = null;

    using var nextHost = cell.NewSynchronizer();
    var sync = restart ? nextHost : cell.Sync;
    if (restart)
    {
      await Assert.That(sync.CalculateCellState(repository).StoppedBecauseRecentLogEvent).IsTrue();
      cell.Clock.Now += quiet;
    }
    var settled = sync.CalculateCellState(repository);
    await Assert.That(settled.StoppedBecauseRecentLogEvent).IsFalse();
    await Assert.That(sync.CaptureLogWatermark(repository)).IsEqualTo(load.ForeignID);
    var returns = repository.MostRecentLogEntryForForeignID(unload.ForeignID);
    await Assert.That(returns.Result).IsEqualTo("UNLOAD");
    await Assert.That(returns.LocationNum).IsEqualTo(101);
    await Assert
      .That(returns.Material.Select(m => m.MaterialID))
      .IsEquivalentTo(original.Select(m => m.MaterialID));
    await Assert
      .That(repository.MostRecentLogEntryForForeignID(load.ForeignID).Result)
      .IsEqualTo("LOAD");
    cell.Native.Received(1).DeleteLogs(load.ForeignID);
    var history = repository.GetRecentLog(0).ToImmutableList();
    sync.CalculateCellState(repository);
    await Assert.That(repository.GetRecentLog(0)).IsEquivalentTo(history);
  }

  [Test]
  [Arguments(false, Categories = ["default"])]
  [Arguments(true, Categories = ["other-station-opted-in"])]
  public async Task OtherStationsStillWaitForALaterControllerEvent(bool optInOtherStation)
  {
    using var cell = new Cell(
      new MazakConfig
      {
        DBType = MazakDbType.MazakSmooth,
        LoadStationNumbers = [101, 102],
        TrailingLoadUnloadQuietPeriods = optInOtherStation
          ? ImmutableDictionary<int, TimeSpan>.Empty.Add(102, TimeSpan.FromSeconds(1))
          : ImmutableDictionary<int, TimeSpan>.Empty,
        CanQuarantineMissingMaterial = _ => false,
      }
    );
    var load = cell.Start with { Code = LogCode.LoadEnd, FixedQuantity = 3 };
    cell.Data = cell.Data with { Logs = [load] };
    cell.Sync.CalculateCellState(cell.Repository);
    cell.Clock.Now += TimeSpan.FromMinutes(1);
    await Assert
      .That(cell.Sync.CalculateCellState(cell.Repository).PalletWithUnprocessedUnloads)
      .IsEqualTo(1);
    await Assert.That(cell.Sync.CaptureLogWatermark(cell.Repository)).IsEmpty();
    cell.Data = cell.Data with
    {
      Logs = [load, cell.End with { Code = LogCode.MachineCycleStart }],
    };
    await Assert
      .That(cell.Sync.CalculateCellState(cell.Repository).PalletWithUnprocessedUnloads)
      .IsNull();
    await Assert
      .That(cell.Repository.MostRecentLogEntryForForeignID(load.ForeignID).Result)
      .IsEqualTo("LOAD");
  }
}
