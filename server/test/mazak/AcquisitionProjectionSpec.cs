#nullable enable
using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BlackMaple.MachineFramework;
using MazakMachineInterface;
using NSubstitute;

namespace BlackMaple.FMSInsight.Mazak.Tests;

public sealed partial class MazakAcquisitionSpec
{
  [Test]
  [Arguments(1, false, false, Categories = ["default"])]
  [Arguments(101, false, false, Categories = ["default-offset"])]
  [Arguments(101, true, false, Categories = ["strict-trailing"])]
  [Arguments(101, true, true, Categories = ["strict-refused"])]
  public async Task PendingLoadUnloadProjectionRetainsItsPalletAndCurrentQueueFacts(
    int startingPallet,
    bool requireResolution,
    bool groupHasBoundary
  )
  {
    using var cell = new Cell();
    var json = new JsonSerializerOptions();
    FMSInsightWebHost.JsonSettings(json);
    var jobs = JsonSerializer.Deserialize<NewJobs>(
      File.ReadAllText(Path.Combine("..", "..", "..", "sample-newjobs", "fixtures-queues.json")),
      json
    )!;
    cell.Repository.AddJobs(jobs, null, addAsCopiedToSystem: true);
    var data = JsonSerializer.Deserialize<MazakAllDataAndLogs>(
      File.ReadAllText(
        Path.Combine("..", "..", "..", "mazak", "read-snapshots", "basic-after-load.data.json")
      ),
      json
    )!;
    var assignment = data.PalletSubStatuses.Single();
    var schedule = data.Schedules.Single(s => s.Id == assignment.ScheduleID);
    var unique = MazakPart.ParseCommentInfo(schedule.Comment).Unique;
    var job = jobs.Jobs.Single(j => j.UniqueStr == unique);
    var configuration = new MazakConfig
    {
      DBType = MazakDbType.MazakSmooth,
      StartingPalletNumber = startingPallet,
      LoadStationNumbers = requireResolution ? [21, 22] : null,
      LoadStationsRequiringResolution = requireResolution ? [21] : [],
      ResolveLoadUnloadTransaction = requireResolution
        ? (_, _) => new MazakLoadUnloadResolution.UnableToResolve("No verified source")
        : null,
    };
    var settings = new FMSSettings { QuarantineQueue = "quarantine" };
    settings.Queues["castings"] = new QueueInfo();
    settings.Queues["quarantine"] = new QueueInfo();
    var pallet = configuration.TranslatePalletNumber(assignment.PalletNumber);
    var previous = cell.Repository.AllocateMaterialID(unique, job.PartName, job.Processes.Count);
    cell.Repository.RecordLoadUnloadComplete(
      toLoad:
      [
        new MaterialToLoadOntoFace
        {
          MaterialIDs = [previous],
          Process = 1,
          Path = 1,
          FaceNum = 1,
          ActiveOperationTime = TimeSpan.Zero,
        },
      ],
      toUnload: [],
      previouslyLoaded: [],
      previouslyUnloaded: [],
      pallet: pallet,
      lulNum: 1,
      totalElapsed: TimeSpan.Zero,
      timeUTC: cell.Clock.Now.UtcDateTime.AddMinutes(-10),
      externalQueues: ImmutableDictionary<string, string>.Empty
    );
    long QueueRaw()
    {
      var id = cell.Repository.AllocateMaterialID(unique, job.PartName, job.Processes.Count);
      cell.Repository.RecordAddMaterialToQueue(id, 0, "castings", -1, null, "SetByOperator");
      return id;
    }
    var raw = QueueRaw();
    var pending = cell.Start with
    {
      Code = LogCode.UnloadEnd,
      Pallet = assignment.PalletNumber,
      FullPartName = schedule.PartName,
      JobPartName = job.PartName,
      FixedQuantity = 1,
    };
    var pendingLoad = pending with
    {
      Code = LogCode.LoadEnd,
      ForeignID = "LG20261105-115800-002.csv",
    };
    var movement = cell.End with
    {
      Code = LogCode.PalletMoveComplete,
      Pallet = assignment.PalletNumber,
      FromPosition = "LS01",
      TargetPosition = "S01",
    };
    cell.Data = data with
    {
      Logs =
        groupHasBoundary ? [pending, pendingLoad, movement]
        : requireResolution ? [pending, pendingLoad]
        : [pending],
    };
    using var synchronization = new MazakSync(cell.Native, settings, configuration, cell.Clock);
    var acquired = synchronization.AcquireCellState("");
    var receipt = synchronization.ReconcileCellState(cell.Repository, acquired);
    var state = receipt.State;
    await Assert.That(state.PalletWithUnprocessedUnloads).IsEqualTo(pallet);
    await Assert.That(state.StoppedBecauseRecentLogEvent).IsTrue();
    await Assert
      .That(state.CurrentStatus.Material.Single(m => m.Location.PalletNum == pallet).MaterialID)
      .IsEqualTo(requireResolution ? -1L : raw);
    if (requireResolution)
    {
      var queued = state.CurrentStatus.Material.Single(m => m.MaterialID == raw);
      await Assert.That(queued.Location.CurrentQueue).IsEqualTo("castings");
      await Assert.That(cell.Repository.IsMaterialInQueue(raw)).IsTrue();
    }

    // Current queue corrections contribute to a projection of retained controller tables, but
    // the incomplete batch must not revive the former pallet identity or process its events.
    cell.Repository.RecordRemoveMaterialFromAllQueues(raw, 0);
    var replacement = QueueRaw();
    var correctedHistory = cell.Repository.GetRecentLog(0).ToImmutableList();
    cell.Native.ClearReceivedCalls();
    var rebuilt = BuildCurrentStatus.Build(
      cell.Repository,
      settings,
      configuration,
      state.AllData,
      BuildCurrentStatus.FindMachineGroupName(cell.Repository),
      state.PalletWithUnprocessedUnloads,
      state.CurrentStatus.TimeOfCurrentStatusUTC
    );
    await Assert
      .That(rebuilt.Material.Single(m => m.Location.PalletNum == pallet).MaterialID)
      .IsEqualTo(requireResolution ? -1L : replacement);
    await Assert
      .That(rebuilt.TimeOfCurrentStatusUTC)
      .IsEqualTo(state.CurrentStatus.TimeOfCurrentStatusUTC);
    await Assert.That(cell.Repository.GetRecentLog(0)).IsEquivalentTo(correctedHistory);
    await Assert.That(cell.Native.ReceivedCalls()).IsEmpty();

    var replayed = synchronization.ReconcileCellState(cell.Repository, acquired);
    await Assert.That(replayed.State.PalletWithUnprocessedUnloads).IsEqualTo(pallet);
    await Assert.That(replayed.State.CurrentStatus.Material).IsEquivalentTo(rebuilt.Material);
    await Assert.That(replayed.CommittedLogWatermark).IsEqualTo(receipt.CommittedLogWatermark);
    await Assert.That(cell.Repository.GetRecentLog(0)).IsEquivalentTo(correctedHistory);
    await Assert.That(cell.Native.ReceivedCalls()).IsEmpty();
  }
}
