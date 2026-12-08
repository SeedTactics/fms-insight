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
  [Arguments(101, true, true, Categories = ["strict-discrepancy"])]
  public async Task PendingLoadUnloadProjectionRetainsItsPalletAndCurrentQueueFacts(
    int startingPallet,
    bool requireResolution,
    bool groupHasBoundary
  )
  {
    using var cell = new Cell();
    var (data, jobs) = QueueProjectionFixture(cell.Repository);
    var assignment = data.PalletSubStatuses.Single();
    var schedule = data.Schedules.Single(s => s.Id == assignment.ScheduleID);
    var unique = MazakPart.ParseCommentInfo(schedule.Comment).Unique;
    var job = jobs.Jobs.Single(j => j.UniqueStr == unique);
    long? watchedMaterial = null;
    long? laterLoadedMaterial = null;
    var queueAlarm = new CurrentStatusAlarm
    {
      Code = "material-awaiting-check",
      Message = "Material in castings awaits inspection.",
      Impact = AlarmImpact.Informational,
    };
    var configuration = new MazakConfig
    {
      DBType = MazakDbType.MazakSmooth,
      CsvLogSource = groupHasBoundary ? "west" : null,
      StartingPalletNumber = startingPallet,
      LoadStationNumbers = requireResolution ? [21, 22] : null,
      ExactLoadUnloadStations = requireResolution ? [21] : [],
      ResolveLoadUnloadTransaction = requireResolution
        ? (_, visit) =>
          visit.LoadStation == 21
            ? new MazakLoadUnloadResolution.UnableToResolve("No verified source")
            : new MazakLoadUnloadResolution.NotApplicable()
        : null,
      AdjustCurrentStatus = (repo, status) =>
        watchedMaterial is long id && repo.IsMaterialInQueue(id)
          ? status.AddAlarm(queueAlarm)
          : status,
    };
    var settings = new FMSSettings { QuarantineQueue = "quarantine" };
    settings.Queues["castings"] = new QueueInfo();
    settings.Queues["quarantine"] = new QueueInfo();
    var pallet = configuration.TranslatePalletNumber(assignment.PalletNumber);
    var previous = cell.Repository.AllocateMaterialID(unique, job.PartName, job.Processes.Count);
    var loadedFace = new MaterialToLoadOntoFace
    {
      MaterialIDs = [previous],
      Process = 1,
      Path = 1,
      FaceNum = 1,
      ActiveOperationTime = TimeSpan.Zero,
    };
    var loadedFaces = ImmutableList.Create(loadedFace);
    long? untouchedFaceMaterial = null;
    long? queuedForUntouchedFace = null;
    if (groupHasBoundary)
    {
      var onFace = cell.Repository.AllocateMaterialID(unique, job.PartName, job.Processes.Count);
      untouchedFaceMaterial = onFace;
      loadedFaces = loadedFaces.Add(
        loadedFace with
        {
          MaterialIDs = [onFace],
          Process = 2,
          FaceNum = 2,
        }
      );
      var queued = cell.Repository.AllocateMaterialID(unique, job.PartName, job.Processes.Count);
      queuedForUntouchedFace = queued;
      cell.Repository.RecordAddMaterialToQueue(
        queued,
        1,
        job.Processes[1].Paths[0].InputQueue,
        -1,
        null,
        "SetByOperator"
      );
    }
    cell.Repository.RecordLoadUnloadComplete(
      toLoad: loadedFaces,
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
    if (groupHasBoundary)
      laterLoadedMaterial = QueueRaw();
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
    var laterPallet = data.Pallets.Max(p => p.PalletNumber) + 1;
    var laterInsightPallet = configuration.TranslatePalletNumber(laterPallet);
    var laterUnload = pending with
    {
      ForeignID = "LG20261105-120000-001.csv",
      TimeUTC = movement.TimeUTC.AddMinutes(1),
      Pallet = laterPallet,
      StationNumber = 2,
    };
    var laterLoad = laterUnload with
    {
      ForeignID = "LG20261105-120000-002.csv",
      Code = LogCode.LoadEnd,
    };
    var laterMove = movement with
    {
      ForeignID = "LG20261105-120001-001.csv",
      Pallet = laterPallet,
      TimeUTC = laterLoad.TimeUTC.AddSeconds(1),
    };
    if (groupHasBoundary)
    {
      var laterPrevious = cell.Repository.AllocateMaterialID(
        unique,
        job.PartName,
        job.Processes.Count
      );
      cell.Repository.RecordLoadUnloadComplete(
        toLoad:
        [
          new MaterialToLoadOntoFace
          {
            MaterialIDs = [laterPrevious],
            Process = 1,
            Path = 1,
            FaceNum = 1,
            ActiveOperationTime = TimeSpan.Zero,
          },
        ],
        previouslyLoaded: [],
        toUnload: [],
        previouslyUnloaded: [],
        pallet: laterInsightPallet,
        lulNum: 22,
        totalElapsed: TimeSpan.Zero,
        timeUTC: cell.Clock.Now.UtcDateTime.AddMinutes(-9),
        externalQueues: ImmutableDictionary<string, string>.Empty
      );
      data = data with
      {
        Pallets = data
          .Pallets.Append(
            data.Pallets.First(p => p.PalletNumber == assignment.PalletNumber) with
            {
              PalletNumber = laterPallet,
            }
          )
          .ToImmutableList(),
        PalletSubStatuses = data
          .PalletSubStatuses.Append(assignment with { PartProcessNumber = 2 })
          .Append(assignment with { PalletNumber = laterPallet })
          .ToImmutableList(),
        PalletPositions = data
          .PalletPositions.Append(
            new MazakPalletPositionRow { PalletNumber = laterPallet, PalletPosition = "M013" }
          )
          .ToImmutableList(),
      };
    }
    cell.Data = data with
    {
      Logs =
        groupHasBoundary ? [pending, pendingLoad, movement, laterUnload, laterLoad, laterMove]
        : requireResolution ? [pending, pendingLoad]
        : [pending],
    };
    using var synchronization = new MazakSync(cell.Native, settings, configuration, cell.Clock);
    var acquired = synchronization.AcquireCellState("");
    var receipt = synchronization.ReconcileCellState(cell.Repository, acquired, "WestMachines");
    var state = receipt.State;
    await Assert
      .That(state.PalletWithUnprocessedUnloads)
      .IsEqualTo(groupHasBoundary ? null : (int?)pallet);
    await Assert.That(state.StoppedBecauseRecentLogEvent).IsEqualTo(!groupHasBoundary);
    await Assert
      .That(MaterialOnFace(state.CurrentStatus, 1))
      .IsEqualTo(requireResolution ? -1L : raw);
    if (requireResolution)
    {
      var queued = state.CurrentStatus.Material.Single(m => m.MaterialID == raw);
      await Assert.That(queued.Location.CurrentQueue).IsEqualTo("castings");
      await Assert.That(cell.Repository.IsMaterialInQueue(raw)).IsTrue();
    }
    if (groupHasBoundary)
    {
      await AssertUntouchedFaceAndQueue(state.CurrentStatus);
      await Assert.That(state.CurrentStatus.Alarms).DoesNotContain(queueAlarm.Message);
      var blocked = MazakUnaccountedVisit.ReadForPallet(cell.Repository, pallet).Single();
      await Assert.That(blocked.Controller).IsEqualTo("west");
      await Assert.That(blocked.LoadStation).IsEqualTo(21);
      await Assert.That(blocked.Pallet).IsEqualTo(pallet);
      await Assert
        .That(blocked.Transfers.Select(e => e.ForeignID))
        .IsEquivalentTo([
          configuration.CsvLogForeignID(pending.ForeignID),
          configuration.CsvLogForeignID(pendingLoad.ForeignID),
        ]);
      await Assert.That(blocked.Reason).IsEqualTo("No verified source");
      await Assert.That(receipt.CommittedLogWatermark).IsEqualTo(laterMove.ForeignID);
      await Assert
        .That(state.CurrentStatus.Pallets[laterInsightPallet].CurrentPalletLocation.StationGroup)
        .IsEqualTo("WestMachines");
      await Assert
        .That(
          state
            .CurrentStatus.Material.Single(m => m.Location.PalletNum == laterInsightPallet)
            .MaterialID
        )
        .IsEqualTo(laterLoadedMaterial!.Value);
    }

    // Current queue corrections contribute to a projection of retained controller tables, but
    // the incomplete batch must not revive the former pallet identity or process its events.
    cell.Repository.RecordRemoveMaterialFromAllQueues(raw, 0);
    var replacement = QueueRaw();
    watchedMaterial = groupHasBoundary ? replacement : null;
    var correctedHistory = cell.Repository.GetRecentLog(0).ToImmutableList();
    cell.Native.ClearReceivedCalls();
    var rebuilt = synchronization.RebuildCurrentStatus(cell.Repository, state);
    await Assert.That(MaterialOnFace(rebuilt, 1)).IsEqualTo(requireResolution ? -1L : replacement);
    if (groupHasBoundary)
    {
      await AssertUntouchedFaceAndQueue(rebuilt);
      await Assert
        .That(rebuilt.Material.Single(m => m.Location.PalletNum == laterInsightPallet).MaterialID)
        .IsEqualTo(laterLoadedMaterial!.Value);
      var alarm = rebuilt.AlarmDetails!.Single(a => a.Code == "mazak-unaccounted-visit");
      await Assert.That(alarm.Message).Contains("west");
      await Assert.That(alarm.Message).Contains(pendingLoad.ForeignID);
      await Assert.That(alarm.Message).Contains("No verified source");
      await Assert
        .That(rebuilt.Pallets[laterInsightPallet].CurrentPalletLocation.StationGroup)
        .IsEqualTo("WestMachines");
      var overridden = synchronization.RebuildCurrentStatus(
        cell.Repository,
        state,
        "OtherMachines"
      );
      await Assert
        .That(overridden.Pallets[laterInsightPallet].CurrentPalletLocation.StationGroup)
        .IsEqualTo("OtherMachines");
      await Assert.That(rebuilt.AlarmDetails).Contains(queueAlarm);
      await Assert.That(rebuilt.Alarms).Contains(queueAlarm.Message);
    }
    await Assert
      .That(rebuilt.TimeOfCurrentStatusUTC)
      .IsEqualTo(state.CurrentStatus.TimeOfCurrentStatusUTC);
    await Assert.That(cell.Repository.GetRecentLog(0)).IsEquivalentTo(correctedHistory);
    await Assert.That(cell.Native.ReceivedCalls()).IsEmpty();

    var replayed = synchronization.ReconcileCellState(cell.Repository, acquired, "WestMachines");
    await Assert
      .That(replayed.State.PalletWithUnprocessedUnloads)
      .IsEqualTo(groupHasBoundary ? null : (int?)pallet);
    await Assert.That(replayed.State.CurrentStatus.Material).IsEquivalentTo(rebuilt.Material);
    await Assert.That(replayed.CommittedLogWatermark).IsEqualTo(receipt.CommittedLogWatermark);
    await Assert.That(cell.Repository.GetRecentLog(0)).IsEquivalentTo(correctedHistory);
    await Assert.That(cell.Native.ReceivedCalls()).IsEmpty();

    if (groupHasBoundary)
    {
      await Assert.That(replayed.State.CurrentStatus.AlarmDetails).Contains(queueAlarm);
      cell.Repository.RecordRemoveMaterialFromAllQueues(replacement, 0);
      var cleared = synchronization.RebuildCurrentStatus(cell.Repository, replayed.State);
      var blockedAlarm = rebuilt.AlarmDetails!.Single(a => a.Code == "mazak-unaccounted-visit");
      await Assert.That(cleared.AlarmDetails).Contains(blockedAlarm);
      await Assert.That(cleared.Alarms).Contains(blockedAlarm.Message);
      await Assert.That(cleared.AlarmDetails).DoesNotContain(queueAlarm);
      await Assert.That(cleared.Alarms).DoesNotContain(queueAlarm.Message);
    }

    long MaterialOnFace(CurrentStatus status, int face) =>
      status
        .Material.Single(m => m.Location.PalletNum == pallet && m.Location.Face == face)
        .MaterialID;

    async Task AssertUntouchedFaceAndQueue(CurrentStatus status)
    {
      await Assert.That((long?)MaterialOnFace(status, 2)).IsEqualTo(untouchedFaceMaterial);
      var queued = status.Material.Single(m => m.MaterialID == queuedForUntouchedFace);
      await Assert.That(queued.Location.Type).IsEqualTo(InProcessMaterialLocation.LocType.InQueue);
    }
  }

  [Test]
  [Arguments("trailing-face", Categories = ["trailing-face"])]
  [Arguments("trailing-whole-pallet", Categories = ["trailing-whole-pallet"])]
  [Arguments("recorded-whole-pallet", Categories = ["recorded-whole-pallet"])]
  public async Task ProjectionKeepsVerifiedFacesAndSuppressesUnknownRequests(string scenario)
  {
    using var cell = new Cell();
    var (data, jobs) = QueueProjectionFixture(cell.Repository);
    var assignment = data.PalletSubStatuses.Single();
    var pallet = assignment.PalletNumber;
    var schedule = data.Schedules.Single(row => row.Id == assignment.ScheduleID);
    var job = jobs.Jobs.Single(j => j.UniqueStr == MazakPart.UniqueFromComment(schedule.Comment));
    var inputQueue = job.Processes[0].Paths[0].InputQueue
      ?? throw new InvalidOperationException("The projection fixture requires an input queue.");
    var verified = cell.Repository.AllocateMaterialID(
      job.UniqueStr,
      job.PartName,
      job.Processes.Count
    );
    var queued = cell.Repository.AllocateMaterialID(
      job.UniqueStr,
      job.PartName,
      job.Processes.Count
    );
    cell.Repository.RecordAddMaterialToQueue(queued, 0, inputQueue, -1, null, "SetByOperator");

    var load = cell.Start with
    {
      Code = LogCode.LoadEnd,
      Pallet = pallet,
      FullPartName = schedule.PartName,
      JobPartName = job.PartName,
      FixedQuantity = 1,
    };
    var depart = cell.End with
    {
      Code = LogCode.PalletMoveComplete,
      Pallet = pallet,
      FromPosition = "LS011",
      TargetPosition = "S011",
    };
    var unknown = load with
    {
      Code = LogCode.UnloadEnd,
      ForeignID = "LG20261105-115950-001.csv",
      TimeUTC = depart.TimeUTC.AddSeconds(15),
      Process = scenario == "trailing-face" ? 2 : 0,
    };
    var boundary = depart with
    {
      ForeignID = "LG20261105-115955-001.csv",
      TimeUTC = unknown.TimeUTC.AddSeconds(5),
    };
    var config = cell.Config with
    {
      ExactLoadUnloadStations = [1],
      ResolveLoadUnloadTransaction = (_, visit) =>
        visit.Loads.Any(e => e.ForeignId == load.ForeignID)
          ? new MazakLoadUnloadResolution.Resolved
          {
            MaterialForLoads = ImmutableDictionary<string, MazakResolvedLoad>.Empty.Add(
              load.ForeignID,
              new() { MaterialIds = [verified] }
            ),
            MaterialForUnloads = [],
          }
          : new MazakLoadUnloadResolution.UnableToResolve("Unknown fixture"),
    };
    var request = new LoadAction
    {
      LoadStation = 1,
      Process = 1,
      Part = job.PartName,
      Comment = schedule.Comment,
      Qty = 1,
    };
    var specificFace = scenario == "trailing-face";
    var persisted = scenario == "recorded-whole-pallet";
    cell.Data = data with
    {
      PalletSubStatuses = specificFace
        ? [assignment, assignment with { PartProcessNumber = 2 }]
        : [],
      PalletPositions = [new() { PalletNumber = pallet, PalletPosition = "LS011" }],
      LoadActions = specificFace ? [] : [request, request with { LoadEvent = true }],
      Logs = persisted ? [load, depart, unknown, boundary] : [load, depart, unknown],
    };
    var settings = new FMSSettings();
    settings.Queues[inputQueue] = new QueueInfo();
    using var sync = new MazakSync(cell.Native, settings, config, cell.Clock);
    var state = sync.ReconcileCellState(cell.Repository, sync.AcquireCellState("")).State;
    await Assert.That(state.StoppedBecauseRecentLogEvent).IsEqualTo(!persisted);
    await Assert.That(cell.Repository.IsMaterialInQueue(queued)).IsTrue();
    await Check(state.CurrentStatus);
    await Check(sync.RebuildCurrentStatus(cell.Repository, state));

    async Task Check(CurrentStatus status)
    {
      var onPallet = status.Material.Where(m => m.Location.PalletNum == pallet).ToImmutableList();
      if (specificFace)
      {
        await Assert
          .That(onPallet.Single(m => m.Location.Face == 1).MaterialID)
          .IsEqualTo(verified);
        await Assert.That(onPallet.Single(m => m.Location.Face == 2).MaterialID).IsEqualTo(-1L);
      }
      else
      {
        await Assert.That(onPallet.Single().MaterialID).IsEqualTo(-1L);
        await Assert
          .That(status.Material.Single(m => m.Action.LoadOntoPalletNum == pallet).MaterialID)
          .IsEqualTo(-1L);
      }
      await Assert
        .That(status.Material.Single(m => m.MaterialID == queued).Action.Type)
        .IsEqualTo(InProcessMaterialAction.ActionType.Waiting);
    }
  }

  [Test]
  public async Task PendingSplitHandoffKeepsVerifiedMaterialOnAnotherSubgroup()
  {
    using var cell = new Cell();
    var (data, jobs) = QueueProjectionFixture(cell.Repository);
    var assignment = data.PalletSubStatuses.Single();
    var pallet = assignment.PalletNumber;
    var schedule = data.Schedules.Single(s => s.Id == assignment.ScheduleID);
    var job = jobs.Jobs.Single(j => j.UniqueStr == MazakPart.UniqueFromComment(schedule.Comment));
    var inputQueue = job.Processes[0].Paths[0].InputQueue!;
    const int splitFace = 3;
    var handoffJob = job with
    {
      UniqueStr = "handoff-job",
      PartName = "handoff",
      Processes = job
        .Processes.Select(process =>
          process with
          {
            Paths =
            [
              process.Paths[0] with
              {
                InputQueue = null,
                Fixture = "handoff-fixture",
                Face = splitFace,
              },
            ],
          }
        )
        .ToImmutableList(),
    };
    cell.Repository.AddJobs(
      new NewJobs { ScheduleId = "handoff-schedule", Jobs = [handoffJob] },
      null,
      addAsCopiedToSystem: true
    );
    var handoffSchedule = schedule with
    {
      Id = 999,
      PartName = "handoff:0:1:2",
      Comment = "handoff-job-2-1-InsightS",
      Processes = [schedule.Processes.First()],
    };
    var installedPart = data.Parts.First(p => p.PartName == schedule.PartName);
    var handoffPart = installedPart with
    {
      PartName = handoffSchedule.PartName,
      Comment = handoffSchedule.Comment,
      Processes = [installedPart.Processes.First() with { ProcessNumber = 1, Fixture = "F:0:1:3" }],
    };
    var verified = cell.Repository.AllocateMaterialID(
      job.UniqueStr,
      job.PartName,
      job.Processes.Count
    );
    var queued = cell.Repository.AllocateMaterialID(
      job.UniqueStr,
      job.PartName,
      job.Processes.Count
    );
    cell.Repository.RecordAddMaterialToQueue(queued, 0, inputQueue, -1, null, "SetByOperator");
    cell.Repository.RecordLoadUnloadComplete(
      toLoad:
      [
        new MaterialToLoadOntoFace
        {
          MaterialIDs = [verified],
          Process = 1,
          Path = 1,
          FaceNum = 1,
          ActiveOperationTime = TimeSpan.Zero,
        },
      ],
      previouslyLoaded: [],
      toUnload: [],
      previouslyUnloaded: [],
      lulNum: 1,
      pallet: pallet,
      totalElapsed: TimeSpan.Zero,
      timeUTC: cell.Start.TimeUTC.AddMinutes(-1),
      externalQueues: ImmutableDictionary<string, string>.Empty
    );

    cell.Data = data with
    {
      Parts = data.Parts.Append(handoffPart),
      Schedules = data.Schedules.Append(handoffSchedule),
      PalletSubStatuses =
      [
        assignment,
        assignment with
        {
          ScheduleID = handoffSchedule.Id,
          FixQuantity = 1,
        },
      ],
      PalletPositions = [new() { PalletNumber = pallet, PalletPosition = "LS011" }],
      LoadActions = [],
      Logs =
      [
        cell.Start with
        {
          Code = LogCode.LoadEnd,
          Pallet = pallet,
          FullPartName = handoffPart.PartName,
          JobPartName = handoffJob.PartName,
          FixedQuantity = 1,
        },
      ],
    };
    var settings = new FMSSettings();
    settings.Queues[inputQueue] = new QueueInfo();
    using var sync = new MazakSync(cell.Native, settings, cell.Config, cell.Clock);
    var state = sync.ReconcileCellState(cell.Repository, sync.AcquireCellState("")).State;
    await Assert.That(state.PalletWithUnprocessedUnloads).IsEqualTo(pallet);
    await Check(state.CurrentStatus);
    await Check(sync.RebuildCurrentStatus(cell.Repository, state));
    await Check(
      BuildCurrentStatus.Build(
        cell.Repository,
        settings,
        cell.Config,
        cell.Data,
        "MC",
        pallet,
        cell.Clock.Now.UtcDateTime
      )
    );

    async Task Check(CurrentStatus status)
    {
      var onPallet = status.Material.Where(m => m.Location.PalletNum == pallet).ToImmutableList();
      await Assert.That(onPallet.Single(m => m.Location.Face == 1).MaterialID).IsEqualTo(verified);
      await Assert
        .That(onPallet.Single(m => m.Location.Face == splitFace).MaterialID)
        .IsEqualTo(-1L);
      await Assert
        .That(status.Material.Single(m => m.MaterialID == queued).Location.Type)
        .IsEqualTo(InProcessMaterialLocation.LocType.InQueue);
    }
  }

  private static (MazakAllDataAndLogs Data, NewJobs Jobs) QueueProjectionFixture(
    IRepository repository
  )
  {
    var json = new JsonSerializerOptions();
    FMSInsightWebHost.JsonSettings(json);
    var jobs = JsonSerializer.Deserialize<NewJobs>(
      File.ReadAllText(Path.Combine("..", "..", "..", "sample-newjobs", "fixtures-queues.json")),
      json
    )!;
    repository.AddJobs(jobs, null, addAsCopiedToSystem: true);
    var data = JsonSerializer.Deserialize<MazakAllDataAndLogs>(
      File.ReadAllText(
        Path.Combine("..", "..", "..", "mazak", "read-snapshots", "basic-after-load.data.json")
      ),
      json
    )!;
    return (data, jobs);
  }
}
