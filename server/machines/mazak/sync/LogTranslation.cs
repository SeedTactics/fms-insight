/* Copyright (c) 2024, John Lenz

All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

    * Redistributions of source code must retain the above copyright
      notice, this list of conditions and the following disclaimer.

    * Redistributions in binary form must reproduce the above
      copyright notice, this list of conditions and the following
      disclaimer in the documentation and/or other materials provided
      with the distribution.

    * Neither the name of John Lenz, Black Maple Software, SeedTactics,
      nor the names of other contributors may be used to endorse or
      promote products derived from this software without specific
      prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
 */
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using BlackMaple.MachineFramework;
using MWI = BlackMaple.MachineFramework;

namespace MazakMachineInterface
{
  public class LogTranslation
  {
    private const string ToolSnapshotUnavailableKey = "MazakToolSnapshotUnavailable";
    private readonly IRepository repo;
    private readonly MazakAllDataAndLogs mazakData;
    private readonly string machGroupName;
    private readonly FMSSettings fmsSettings;
    private readonly Action<LogChunk> onMazakLog;
    private readonly MazakConfig mazakConfig;
    private readonly ImmutableList<ToolPocketRow> tools;
    private readonly DateTime? observationTimeUtc;
    private readonly Func<IReadOnlyList<LogEntry>, bool> closeTrailingLoadUnload;
    private ImmutableList<PendingMazakVisit> pendingVisits;

    private LogTranslation(
      IRepository repo,
      MazakAllDataAndLogs mazakData,
      string machGroupName,
      FMSSettings fmsSettings,
      Action<LogChunk> onMazakLog,
      MazakConfig mazakConfig,
      ImmutableList<ToolPocketRow> tools,
      DateTime? observationTimeUtc,
      Func<IReadOnlyList<LogEntry>, bool> closeTrailingLoadUnload,
      ImmutableList<PendingMazakVisit> pendingVisits
    )
    {
      this.repo = repo;
      this.mazakData = mazakData;
      this.machGroupName = machGroupName;
      this.fmsSettings = fmsSettings;
      this.onMazakLog = onMazakLog;
      this.mazakConfig = mazakConfig;
      this.tools = tools;
      this.observationTimeUtc = observationTimeUtc;
      this.closeTrailingLoadUnload = closeTrailingLoadUnload;
      this.pendingVisits = pendingVisits;
    }

    public static HandleEventResult HandleEvents(
      IRepository repo,
      MazakAllDataAndLogs mazakData,
      string machGroupName,
      FMSSettings fmsSettings,
      Action<LogChunk> onMazakLog,
      MazakConfig mazakConfig,
      ImmutableList<ToolPocketRow> tools,
      DateTime? observationTimeUtc = null
    ) =>
      HandleEvents(
        repo,
        mazakData,
        machGroupName,
        fmsSettings,
        onMazakLog,
        mazakConfig,
        tools,
        observationTimeUtc,
        closeTrailingLoadUnload: null,
        pendingVisits: []
      );

    internal static HandleEventResult HandleEvents(
      IRepository repo,
      MazakAllDataAndLogs mazakData,
      string machGroupName,
      FMSSettings fmsSettings,
      Action<LogChunk> onMazakLog,
      MazakConfig mazakConfig,
      ImmutableList<ToolPocketRow> tools,
      DateTime? observationTimeUtc,
      Func<IReadOnlyList<LogEntry>, bool> closeTrailingLoadUnload,
      ImmutableList<PendingMazakVisit> pendingVisits
    )
    {
      // Use the repository key throughout translation, including the resolver's receipt lookups.
      // The caller retains raw filenames in its controller observation and acknowledgment.
      var prefix = mazakConfig?.CsvLogForeignIDPrefix;
      if (!string.IsNullOrEmpty(prefix))
        mazakData = mazakData with
        {
          Logs = mazakData
            .Logs.Select(e => e with { ForeignID = prefix + e.ForeignID })
            .ToImmutableList(),
        };
      var t = new LogTranslation(
        repo: repo,
        mazakData: mazakData,
        machGroupName: machGroupName,
        fmsSettings: fmsSettings,
        onMazakLog: onMazakLog,
        mazakConfig: mazakConfig,
        tools: tools,
        observationTimeUtc: observationTimeUtc,
        closeTrailingLoadUnload: closeTrailingLoadUnload,
        pendingVisits: pendingVisits
      );
      return t.Process();
    }

    internal static bool NeedsToolSnapshot(LogEntry e, DateTime nowUtc) =>
      e.Code switch
      {
        LogCode.MachineCycleStart => (nowUtc - e.TimeUTC).Duration() < TimeSpan.FromMinutes(5),
        LogCode.MachineCycleEnd => (nowUtc - e.TimeUTC).Duration() > TimeSpan.FromSeconds(15),
        _ => false,
      };

    public record HandleEventResult
    {
      public required bool StoppedBecauseRecentMachineEvent { get; init; }
      public required int? PalletWithMostRecentEventAsLoadUnloadEnd { get; init; }
      internal ImmutableHashSet<int> PendingExactFaces { get; init; } = [];
      public ImmutableList<MazakUnaccountedVisit> UnaccountedVisits { get; init; } = [];
      internal ImmutableList<PendingMazakVisit> PendingVisits { get; init; } = [];
      public required bool PalletStatusChanged { get; init; }
    }

    private static readonly Serilog.ILogger Log = Serilog.Log.ForContext<LogTranslation>();

    private readonly Dictionary<string, Job> _jobs = [];

    private Job GetJob(string unique)
    {
      if (_jobs.TryGetValue(unique, out Job value))
        return value;
      else
      {
        var j = repo.LoadJob(unique);
        _jobs.Add(unique, j);
        return j;
      }
    }

    #region Events
    // should be union
    public record LogChunk
    {
      public IReadOnlyList<LogEntry> LulEndChunk { get; init; }
      public LogEntry NonLulEndEvt { get; init; }
      public int? PalletForFinalLULEvents { get; init; }
    }

    private static IEnumerable<LogChunk> ChunkLulEvents(
      IEnumerable<LogEntry> entries,
      Func<IReadOnlyList<LogEntry>, bool> closeTrailingLoadUnload = null
    )
    {
      // We want to group the LoadEnd and UnloadEnd events together since Mazak creates
      // one event per process/face. Mazak generates the logs serially and always seems to
      // generate all the load and unload events wit the same filename/foreignID of
      // LGdate-time-001.csv, LGdate-time-002.csv, LGdate-time-003.csv with the date/time identical.
      // Thus, as soon as another non-LUL event is generated, we can assume that the previous
      // chunk is complete and yield it.
      var curChunk = new List<LogEntry>();

      foreach (var e in entries.OrderBy(e => e.ForeignID))
      {
        if (e.Code == LogCode.LoadEnd || e.Code == LogCode.UnloadEnd)
        {
          if (curChunk.Count == 0)
          {
            curChunk.Add(e);
          }
          else if (
            curChunk[0].Pallet == e.Pallet
            // We could check ForeignID prefix matches here, but be more lenient
            // just in case.
            && curChunk[0].TimeUTC.Subtract(e.TimeUTC).Duration() < TimeSpan.FromSeconds(3)
          )
          {
            curChunk.Add(e);
          }
          else
          {
            // yield the current chunk and start a new one
            yield return new LogChunk() { LulEndChunk = curChunk };
            curChunk.Clear();
            curChunk.Add(e);
          }
        }
        else
        {
          // something not LUL, yield the current chunk if there is one
          if (curChunk.Count > 0)
          {
            // yield the current chunk and start a new one
            yield return new LogChunk() { LulEndChunk = curChunk };
            curChunk.Clear();
          }

          yield return new LogChunk() { NonLulEndEvt = e };
        }
      }

      if (curChunk.Count > 0)
      {
        // A backend can opt into another boundary when a fresh scan confirms a quiet group.
        yield return closeTrailingLoadUnload?.Invoke(curChunk) == true
          ? new LogChunk() { LulEndChunk = curChunk }
          : new LogChunk() { LulEndChunk = curChunk, PalletForFinalLULEvents = curChunk[0].Pallet };
      }
    }

    private static ImmutableHashSet<int> ExactFaces(
      MazakConfig config,
      IEnumerable<LogEntry> transfers
    ) =>
      transfers
        .Where(e => e.Pallet > 0 && RequiresExactResolution(config, e))
        .Select(e => Math.Max(0, e.Process))
        .ToImmutableHashSet();

    internal static ImmutableHashSet<int> TrailingExactFaces(
      MazakConfig config,
      IEnumerable<LogEntry> entries,
      int rawPallet
    ) =>
      !config.ExactLoadUnloadStations.IsEmpty
      && ChunkLulEvents(entries).LastOrDefault()
        is { PalletForFinalLULEvents: { } pending, LulEndChunk: { } transfers }
      && pending == rawPallet
        ? ExactFaces(config, transfers)
        : [];

    private HandleEventResult Process()
    {
      var stoppedFromMcEvt = false;
      int? palForFinalEvts = null;
      string lastAttemptedFile = null;
      ImmutableHashSet<int> pendingExactFaces = [];
      var unaccounted = ImmutableList.CreateBuilder<MazakUnaccountedVisit>();
      var attemptedFiles = pendingVisits
        .SelectMany(p => p.Visit.Transfers)
        .Select(e => e.ForeignID)
        .ToImmutableHashSet(StringComparer.Ordinal);
      RetryPendingWrites(unaccounted);

      foreach (
        var e in ChunkLulEvents(
          mazakData.Logs.Where(e => !attemptedFiles.Contains(e.ForeignID)),
          closeTrailingLoadUnload
        )
      )
      {
        if (e.PalletForFinalLULEvents is { } pendingPallet)
        {
          palForFinalEvts = pendingPallet;
          pendingExactFaces = ExactFaces(mazakConfig, e.LulEndChunk);
          break;
        }
        else if (e.LulEndChunk != null)
        {
          var records = e.LulEndChunk;
          lastAttemptedFile = records[^1].ForeignID;
          var requiresResolution = records.Any(entry =>
            RequiresExactResolution(mazakConfig, entry)
          );
          string reason;
          long? previousCounter = null;
          bool awaitingReceipt = false;
          try
          {
            reason = HandleLoadEnd(
              records,
              ref requiresResolution,
              out previousCounter,
              out awaitingReceipt
            );
          }
          catch (Exception ex)
          {
            Log.Error(ex, "Error translating log event at time {t}", records[0].TimeUTC);
            if (!requiresResolution)
              continue;
            reason = ex.Message;
          }
          if (reason is not null)
          {
            var transfer = records.FirstOrDefault(e => RequiresExactResolution(mazakConfig, e))
              ?? records[0];
            var visit = new MazakUnaccountedVisit
            {
              Controller = string.IsNullOrWhiteSpace(mazakConfig.CsvLogSource)
                ? "Mazak"
                : mazakConfig.CsvLogSource,
              LoadStation = HasMappedLoadStation(mazakConfig, transfer)
                ? mazakConfig.TranslateLoadStationNumber(transfer.StationNumber)
                : transfer.StationNumber,
              Pallet = transfer.Pallet > 0 ? mazakConfig.TranslatePalletNumber(transfer.Pallet) : 0,
              Transfers = records.ToImmutableList(),
              Reason = reason,
              PreviousPalletCounter = previousCounter,
            };
            if (awaitingReceipt)
            {
              pendingVisits = pendingVisits.Add(new(visit, AwaitingReceipt: true));
              continue;
            }
            unaccounted.Add(visit);
            try
            {
              visit.Record(repo);
            }
            catch (Exception ex)
            {
              Log.Error(ex, "Unable to record the Mazak visit discrepancy {@Visit}", visit);
              pendingVisits = pendingVisits.Add(new(visit, AwaitingReceipt: false));
            }
            continue;
          }
          try
          {
            onMazakLog(e);
          }
          catch (Exception ex)
          {
            Log.Error(
              ex,
              "Notification failed after translating Mazak load/unload {ForeignId}",
              records[0].ForeignID
            );
          }
        }
        else if (e.NonLulEndEvt != null)
        {
          lastAttemptedFile = e.NonLulEndEvt.ForeignID;
          try
          {
            if (!HandleNonLulEndEvent(e.NonLulEndEvt))
            {
              stoppedFromMcEvt = true;
              break;
            }
            else
            {
              onMazakLog(e);
            }
          }
          catch (Exception ex)
          {
            Log.Error(ex, "Error translating log event at time {t}", e.NonLulEndEvt.TimeUTC);
          }
        }
      }

      // A later event may have been recorded after a temporary repository failure. Give
      // older pending writes one more chance before the caller acknowledges those CSVs.
      if (lastAttemptedFile is not null && !pendingVisits.IsEmpty)
        RetryPendingWrites(unaccounted, beforeForeignId: lastAttemptedFile);

      bool palStChanged = false;
      if (!stoppedFromMcEvt && !palForFinalEvts.HasValue)
      {
        try
        {
          palStChanged = CheckPalletStatusMatchesLogs();
        }
        catch (Exception ex) when (!pendingVisits.IsEmpty)
        {
          Log.Error(ex, "Unable to reconcile Mazak pallet status while retaining pending visits");
        }
      }

      return new HandleEventResult()
      {
        StoppedBecauseRecentMachineEvent = stoppedFromMcEvt,
        PalletWithMostRecentEventAsLoadUnloadEnd = palForFinalEvts,
        PendingExactFaces = pendingExactFaces,
        UnaccountedVisits = unaccounted.ToImmutable(),
        PendingVisits = pendingVisits,
        PalletStatusChanged = palStChanged,
      };
    }

    private bool AllTransfersRecorded(IReadOnlyList<LogEntry> transfers, int pallet, int station) =>
      transfers.All(transfer =>
        repo.GetLogEntriesForForeignID(transfer.ForeignID)
          .Any(receipt => PendingMazakVisit.IsCompletedTransfer(receipt, transfer, pallet, station))
      );

    private void RetryPendingWrites(
      ImmutableList<MazakUnaccountedVisit>.Builder unaccounted,
      string beforeForeignId = null
    )
    {
      foreach (var pending in pendingVisits)
      {
        var visit = pending.Visit;
        var lastForeignId = visit.Transfers[^1].ForeignID;
        if (
          beforeForeignId is not null
          && StringComparer.Ordinal.Compare(lastForeignId, beforeForeignId) >= 0
        )
          continue;

        var retry = pending;
        try
        {
          if (pending.AwaitingReceipt)
          {
            if (AllTransfersRecorded(visit.Transfers, visit.Pallet, visit.LoadStation))
            {
              pendingVisits = pendingVisits.Remove(pending);
              continue;
            }
            retry = pending with { AwaitingReceipt = false };
            unaccounted.Add(visit);
          }

          if (visit.PreviousPalletCounter is null && visit.Pallet > 0)
          {
            // A failed pallet-history read can leave the initial cutoff unavailable.
            // Preserve any replacement load that has since established custody.
            var firstLaterLoad = repo.GetPalletLogEntries(
                visit.Pallet,
                LogType.LoadUnloadCycle,
                "LOAD"
              )
              .FirstOrDefault(log =>
                !log.StartOfCycle
                && StringComparer.Ordinal.Compare(lastForeignId, log.ForeignID) < 0
              );
            if (firstLaterLoad is not null)
              visit = visit with { PreviousPalletCounter = firstLaterLoad.Counter - 1 };
            retry = retry with { Visit = visit };
          }
          if (
            !repo.GetLogEntriesForForeignID(lastForeignId)
              .Any(log => log.Pallet == visit.Pallet && MazakUnaccountedVisit.Read(log) is not null)
          )
            visit.Record(repo);
          pendingVisits = pendingVisits.Remove(pending);
        }
        catch (Exception ex)
        {
          pendingVisits = pendingVisits.Replace(pending, retry);
          Log.Error(ex, "Unable to reconcile the pending Mazak visit {@Visit}", visit);
        }
      }
    }

    private string HandleLoadEnd(
      IReadOnlyList<LogEntry> es,
      ref bool requiresResolution,
      out long? previousCounter,
      out bool awaitingReceipt
    )
    {
      previousCounter = null;
      awaitingReceipt = false;
      if (requiresResolution && es[0].Pallet <= 0)
        return "An exact load or unload requires a valid native pallet number.";
      int pallet = mazakConfig.TranslatePalletNumber(es[0].Pallet);
      var current =
        pallet > 0 ? repo.CurrentPalletLog(pallet, includeLastPalletCycleEvt: true) : [];
      previousCounter = current.LastOrDefault()?.Counter ?? 0;
      if (current.Count > 0 && current[0].LogType == LogType.PalletCycle)
        current.RemoveAt(0);
      int loadStation = mazakConfig.TranslateLoadStationNumber(es[0].StationNumber);
      var pending = PendingForPallet(pallet);
      var filtered = MazakMaterialHistory.WithoutStalePalletMaterial(current, pending);
      var cycle = filtered as List<MWI.LogEntry> ?? filtered.ToList();
      var unknownFaces = MazakMaterialHistory.UnaccountedFaces(
        repo,
        pallet,
        es.SelectMany(e => new[] { e.Process, e.Process - 1 }),
        pending
      );
      // Later visits on the same face may establish verified material again. Ordinary
      // selection could turn the discrepancy into a guessed manufacturing receipt.
      requiresResolution |= es.Any(e =>
        unknownFaces.ContainsKey(e.Process)
        || (e.Code == LogCode.LoadEnd && e.Process > 1 && unknownFaces.ContainsKey(e.Process - 1))
      );
      ImmutableList<MaterialToLoadOntoFace> exactLoads = null;
      ImmutableList<MaterialToUnloadFromFace> exactUnloads = null;
      PalletBasketLoadUnloadCompletion basketCompletion = null;

      if (mazakConfig.ResolveLoadUnloadTransaction is { } resolve)
      {
        // Context and validation only read facts. Ordinary material selection below may allocate
        // material and write paths, so it must run only after choosing the fallback path.
        try
        {
          var context = LoadUnloadContext(
            es,
            cycle,
            pallet,
            loadStation,
            unknownFaces.Keys.ToImmutableHashSet()
          );
          var resolution = resolve(repo, context);
          if (resolution is MazakLoadUnloadResolution.Resolved exact)
          {
            requiresResolution |=
              exact.MaterialForLoads?.Values.Any(load => load?.TrackUnidentifiedMaterial == true)
                == true
              || exact.MaterialForUnloads?.Values.Any(unload => unload?.MaterialUnaccounted == true)
                == true;
            (exactLoads, exactUnloads) = BuildResolvedLoadUnload(context, exact, cycle);
            basketCompletion = exact.BasketCompletion;
          }
          else if (resolution is not MazakLoadUnloadResolution.NotApplicable)
          {
            var reason = (resolution as MazakLoadUnloadResolution.UnableToResolve)?.Reason
              ?? "Missing resolution";
            if (requiresResolution)
              return reason;
            Log.Error(
              "Unable to resolve exact Mazak L/U {ForeignId}: {Reason}. Using ordinary translation.",
              es[0].ForeignID,
              reason
            );
          }
        }
        catch (Exception ex)
        {
          if (requiresResolution)
            return ex.Message;
          Log.Error(
            ex,
            "Unable to resolve exact Mazak L/U {ForeignId}. Using ordinary translation.",
            es[0].ForeignID
          );
        }
      }

      if (exactLoads != null)
      {
        try
        {
          RecordLoadUnload(exactLoads, exactUnloads, basketCompletion);
          AnchorPendingVisits(pallet, previousCounter.Value);
          return null;
        }
        catch (Exception ex)
        {
          // Repository notifications run after SQLite commits. Check the completed transfers
          // before falling back, including when another event shares the same foreign ID.
          bool committed;
          try
          {
            committed = AllTransfersRecorded(es, pallet, loadStation);
          }
          catch (Exception probeError)
          {
            Log.Error(
              probeError,
              "Unable to check the durable result of Mazak load/unload {ForeignId}",
              es[0].ForeignID
            );
            requiresResolution = true;
            awaitingReceipt = true;
            return ex.Message;
          }
          if (committed)
          {
            AnchorPendingVisits(pallet, previousCounter.Value);
            Log.Error(
              ex,
              "Exact Mazak L/U {ForeignId} committed but notification failed. Consuming without replay.",
              es[0].ForeignID
            );
            return null;
          }
          if (requiresResolution)
            return ex.Message;
          Log.Error(
            ex,
            "Exact Mazak L/U {ForeignId} did not commit. Using ordinary translation.",
            es[0].ForeignID
          );
        }
      }

      if (requiresResolution)
        return "No verified material was supplied for the transfer.";
      RecordLoadUnload(FindMatToLoad(es, cycle), FindMatToUnload(es, cycle), null);
      return null;

      void RecordLoadUnload(
        IReadOnlyList<MaterialToLoadOntoFace> loads,
        IReadOnlyList<MaterialToUnloadFromFace> unloads,
        PalletBasketLoadUnloadCompletion baskets
      )
      {
        repo.RecordLoadUnloadComplete(
          toLoad: loads,
          previouslyLoaded: null,
          toUnload: unloads,
          previouslyUnloaded: null,
          pallet: pallet,
          lulNum: loadStation,
          totalElapsed: CalculateElapsed(
            es[0].TimeUTC,
            LogType.LoadUnloadCycle,
            cycle,
            loadStation
          ),
          timeUTC: es[0].TimeUTC,
          externalQueues: fmsSettings.ExternalQueues,
          palletBasketCompletion: baskets
        );
      }
    }

    private static bool HasMappedLoadStation(MazakConfig config, LogEntry e) =>
      config.LoadStationNumbers is not { } stations
      || e.StationNumber > 0 && e.StationNumber <= stations.Count;

    internal static bool RequiresExactResolution(MazakConfig config, LogEntry e) =>
      !config.ExactLoadUnloadStations.IsEmpty
      && (e.Code is LogCode.LoadEnd or LogCode.UnloadEnd)
      && HasMappedLoadStation(config, e)
      && config.ExactLoadUnloadStations.Contains(
        config.TranslateLoadStationNumber(e.StationNumber)
      );

    private MazakLoadUnloadContext LoadUnloadContext(
      IReadOnlyList<LogEntry> events,
      List<MWI.LogEntry> cycle,
      int pallet,
      int station,
      ImmutableHashSet<int> unaccountedFaces
    )
    {
      if (
        events.Any(e => e.Pallet != events[0].Pallet || e.StationNumber != events[0].StationNumber)
      )
        throw new InvalidOperationException("A L/U chunk must have one pallet and station.");
      MazakLoadUnloadFace Face(LogEntry e)
      {
        FindSchedule(e.FullPartName, e.Process, out var unique, out _, out var process);
        return new MazakLoadUnloadFace
        {
          ForeignId = e.ForeignID,
          PartName = e.JobPartName,
          JobUnique = unique,
          Process = process,
          Path = 1,
          Face = e.Process,
          Quantity = e.FixedQuantity,
        };
      }
      return new MazakLoadUnloadContext
      {
        Pallet = pallet,
        LoadStation = station,
        TimeUTC = events[0].TimeUTC,
        Loads = events.Where(e => e.Code == LogCode.LoadEnd).Select(Face).ToImmutableList(),
        Unloads = events.Where(e => e.Code == LogCode.UnloadEnd).Select(Face).ToImmutableList(),
        CurrentPalletLog = cycle.ToImmutableList(),
        UnaccountedPalletFaces = unaccountedFaces,
      };
    }

    private (
      ImmutableList<MaterialToLoadOntoFace>,
      ImmutableList<MaterialToUnloadFromFace>
    ) BuildResolvedLoadUnload(
      MazakLoadUnloadContext context,
      MazakLoadUnloadResolution.Resolved exact,
      List<MWI.LogEntry> cycle
    )
    {
      var faces = context.Loads.Concat(context.Unloads).ToImmutableList();
      if (
        faces.Any(f => string.IsNullOrEmpty(f.ForeignId) || f.Quantity <= 0 || f.Face <= 0)
        || faces.Select(f => f.ForeignId).Distinct().Count() != faces.Count
        || exact.MaterialForLoads == null
        || exact.MaterialForUnloads == null
        || !exact
          .MaterialForLoads.Keys.ToImmutableHashSet()
          .SetEquals(context.Loads.Select(f => f.ForeignId))
        || !exact
          .MaterialForUnloads.Keys.ToImmutableHashSet()
          .SetEquals(context.Unloads.Select(f => f.ForeignId))
      )
        throw new InvalidOperationException(
          "Resolution must cover every raw L/U event exactly once."
        );

      // The same committed placement evidence drives exact transfers and missing-material cleanup.
      var onPallet = GetAllMaterialOnPallet(cycle).ToImmutableDictionary(m => m.MaterialID);
      var loaded = ImmutableHashSet<long>.Empty;
      var unloaded = ImmutableHashSet<long>.Empty;
      var toLoad = ImmutableList.CreateBuilder<MaterialToLoadOntoFace>();
      var toUnload = ImmutableList.CreateBuilder<MaterialToUnloadFromFace>();

      foreach (var face in context.Unloads)
      {
        var resolved = exact.MaterialForUnloads[face.ForeignId]
          ?? throw new InvalidOperationException("Resolved unload must not be null.");
        var destinations = resolved.MaterialIDToDestination;
        var active = TimeSpan.Zero;
        if (resolved.MaterialUnaccounted)
        {
          var replacement = context.Loads.SingleOrDefault(load => load.Face == face.Face);
          if (
            destinations?.IsEmpty != true
            || !context.UnaccountedPalletFaces.Contains(face.Face)
            || onPallet.Values.Any(m => m.Face == face.Face)
            || context.Unloads.Count(unload => unload.Face == face.Face) != 1
            || replacement is null
            || exact.MaterialForLoads[replacement.ForeignId]
              is not { TrackUnidentifiedMaterial: false, MaterialIds.IsEmpty: false }
          )
            throw new InvalidOperationException(
              "An unaccounted unload requires an unresolved pallet face, an empty destination map, and a verified replacement load in the same visit."
            );
        }
        else
        {
          var job = ValidateFaceRoute(face);
          ValidateOwnedMaterial(face, destinations?.Keys.ToImmutableList(), job);
          if (
            destinations.Keys.Any(id =>
              !onPallet.TryGetValue(id, out var mat)
              || mat.Face != face.Face
              || mat.Process != face.Process
              || repo.IsMaterialInQueue(id)
            ) || destinations.Keys.Any(unloaded.Contains)
          )
            throw new InvalidOperationException(
              "Resolved unload material must belong to the current pallet face and process."
            );
          active = TimeSpan.FromTicks(
            job.Processes[face.Process - 1].Paths[face.Path - 1].ExpectedUnloadTime.Ticks
              * face.Quantity
          );
        }
        unloaded = unloaded.Union(destinations.Keys);
        toUnload.Add(
          new MaterialToUnloadFromFace
          {
            MaterialIDToDestination = destinations,
            AdditionalData = resolved.AdditionalData,
            FaceNum = face.Face,
            Process = face.Process,
            ForeignID = face.ForeignId,
            ActiveOperationTime = active,
            UnaccountedQuantity = resolved.MaterialUnaccounted ? face.Quantity : null,
          }
        );
      }
      foreach (
        var group in context.Unloads.GroupBy(f => (f.Face, f.Process, f.JobUnique, f.PartName))
      )
      {
        var expected = onPallet
          .Values.Where(m =>
            m.Face == group.Key.Face
            && m.Process == group.Key.Process
            && m.JobUniqueStr == group.Key.JobUnique
            && m.PartName == group.Key.PartName
          )
          .Select(m => m.MaterialID)
          .ToImmutableHashSet();
        var supplied = group.SelectMany(f =>
          exact.MaterialForUnloads[f.ForeignId].MaterialIDToDestination.Keys
        );
        if (!expected.SetEquals(supplied))
          throw new InvalidOperationException(
            "Resolved unload quantity must match the current pallet material for each job and face."
          );
      }
      foreach (var face in context.Loads)
      {
        var resolved =
          exact.MaterialForLoads[face.ForeignId]
          ?? throw new InvalidOperationException("Resolved load must not be null.");
        var ids = resolved.MaterialIds;
        var job = ValidateFaceRoute(face);
        if (resolved.TrackUnidentifiedMaterial)
        {
          if (ids is null || !ids.IsEmpty)
            throw new InvalidOperationException("An unidentified load cannot select material IDs.");
        }
        else
          ValidateOwnedMaterial(face, ids, job);
        if (
          ids.Any(loaded.Contains)
          || ids.Any(id => onPallet.ContainsKey(id) && !unloaded.Contains(id))
          || onPallet.Values.Any(m => m.Face == face.Face && !unloaded.Contains(m.MaterialID))
        )
          throw new InvalidOperationException(
            "Resolved load duplicates material or overwrites occupied pallet material."
          );
        loaded = loaded.Union(ids);
        toLoad.Add(
          new MaterialToLoadOntoFace
          {
            MaterialIDs = ids,
            AdditionalData = resolved.AdditionalData,
            FaceNum = face.Face,
            Process = face.Process,
            Path = face.Path,
            ForeignID = face.ForeignId,
            ActiveOperationTime = CalculateActiveLoadTime(job, face.Process, face.Quantity),
            UnidentifiedMaterial = resolved.TrackUnidentifiedMaterial
              ? new UnidentifiedPalletLoad
              {
                JobUnique = face.JobUnique,
                PartName = face.PartName,
                NumProcesses = job.Processes.Count,
                Quantity = face.Quantity,
                QuarantineQueue = fmsSettings.QuarantineQueue,
              }
              : null,
          }
        );
      }
      return (toLoad.ToImmutable(), toUnload.ToImmutable());
    }

    private Job ValidateFaceRoute(MazakLoadUnloadFace face)
    {
      var job = string.IsNullOrEmpty(face.JobUnique) ? null : GetJob(face.JobUnique);
      if (
        job == null
        || job.PartName != face.PartName
        || face.Process <= 0
        || face.Process > job.Processes.Count
        || face.Path <= 0
        || face.Path > job.Processes[face.Process - 1].Paths.Count
      )
        throw new InvalidOperationException("Resolved material must have a known job route.");
      return job;
    }

    private void ValidateOwnedMaterial(MazakLoadUnloadFace face, ImmutableList<long> ids, Job job)
    {
      if (ids == null || ids.Count != face.Quantity || ids.Distinct().Count() != ids.Count)
        throw new InvalidOperationException(
          "Resolved material must match the raw face quantity and a known job route."
        );
      foreach (var id in ids)
      {
        var details = id > 0 && id <= MaterialId.MaxValue ? repo.GetMaterialDetails(id) : null;
        if (
          details == null
          || details.JobUnique != face.JobUnique
          || details.PartName != face.PartName
          || details.NumProcesses != job.Processes.Count
          || (details.Paths?.TryGetValue(face.Process, out var path) == true && path != face.Path)
        )
          throw new InvalidOperationException(
            $"Resolved material {id} does not match the raw job/process/path."
          );
      }
    }

    private bool HandleNonLulEndEvent(LogEntry e)
    {
      var translatedPallet = mazakConfig.TranslatePalletNumber(e.Pallet);
      // Mazak uses -1 when an event has no pallet, but log events record zero for no pallet and
      // reject negative pallet numbers.
      var eventPallet = Math.Max(0, translatedPallet);
      var cycle = new List<MWI.LogEntry>();
      if (translatedPallet >= 1)
        cycle = ReadPalletHistory(translatedPallet);

      Log.Debug(
        "Handling mazak event {@event} with pallets {@palletPos} with {@contents}",
        e,
        mazakData.PalletPositions,
        mazakData.PalletSubStatuses
      );

      switch (e.Code)
      {
        case LogCode.LoadBegin:
        {
          FindSchedule(e.FullPartName, e.Process, out _, out _, out var loadJobProc);

          repo.RecordLoadStart(
            mats:
            [
              new EventLogMaterial()
              {
                MaterialID = -1,
                Process = loadJobProc,
                Face = 0,
              },
            ],
            pallet: eventPallet,
            lulNum: mazakConfig.TranslateLoadStationNumber(e.StationNumber),
            timeUTC: e.TimeUTC,
            foreignId: e.ForeignID
          );

          break;
        }

        case LogCode.UnloadBegin:

          repo.RecordUnloadStart(
            mats: GetMaterialOnPallet(e, cycle).Select(m => m.Mat),
            pallet: eventPallet,
            lulNum: mazakConfig.TranslateLoadStationNumber(e.StationNumber),
            timeUTC: e.TimeUTC,
            foreignId: e.ForeignID
          );

          break;

        case LogCode.MachineCycleStart:
        {
          int mcNum = e.StationNumber;
          if (
            mazakConfig.MachineNumbers != null
            && mcNum > 0
            && mcNum <= mazakConfig.MachineNumbers.Count
          )
          {
            mcNum = mazakConfig.MachineNumbers[mcNum - 1];
          }

          IEnumerable<ToolSnapshot> pockets = null;
          if (NeedsToolSnapshot(e, observationTimeUtc ?? DateTime.UtcNow))
          {
            pockets = ToolsToSnapshot(mcNum, tools);
          }

          var machineMats = GetMaterialOnPallet(e, cycle);
          LookupProgram(machineMats, e, out var progName, out var progRev);
          repo.RecordMachineStart(
            mats: machineMats.Select(m => m.Mat),
            pallet: eventPallet,
            statName: machGroupName,
            statNum: mcNum,
            program: progName,
            timeUTC: e.TimeUTC,
            pockets: pockets,
            foreignId: e.ForeignID,
            extraData: MachineEventDetails(progRev, pockets is null)
          );

          break;
        }

        case LogCode.MachineCycleEnd:
        {
          int mcNum = e.StationNumber;
          if (
            mazakConfig.MachineNumbers != null
            && mcNum > 0
            && mcNum <= mazakConfig.MachineNumbers.Count
          )
          {
            mcNum = mazakConfig.MachineNumbers[mcNum - 1];
          }

          // Tool snapshots take ~5 seconds from the end of the cycle until the updated tools are available in open database kit,
          // so stop processing log entries if the machine cycle end occurred 15 seconds in the past.
          if (!NeedsToolSnapshot(e, observationTimeUtc ?? DateTime.UtcNow))
          {
            return false;
          }

          var machStart = FindMachineStart(e, cycle, mcNum);
          TimeSpan elapsed;
          IEnumerable<ToolSnapshot> toolsAtStart;
          if (machStart != null)
          {
            elapsed = e.TimeUTC.Subtract(machStart.EndTimeUTC);
            toolsAtStart = repo.ToolPocketSnapshotForCycle(machStart.Counter);
          }
          else
          {
            Log.Debug(
              "Calculating elapsed time for {@entry} did not find a previous cycle event",
              e
            );
            elapsed = TimeSpan.Zero;
            toolsAtStart = Enumerable.Empty<ToolSnapshot>();
          }
          var toolsAtEnd = ToolsToSnapshot(mcNum, tools);

          if (elapsed > TimeSpan.FromSeconds(30))
          {
            var machineMats = GetMaterialOnPallet(e, cycle);
            LookupProgram(machineMats, e, out var progName, out var progRev);
            var s = repo.RecordMachineEnd(
              mats: machineMats.Select(m => m.Mat),
              pallet: eventPallet,
              statName: machGroupName,
              statNum: mcNum,
              program: progName,
              timeUTC: e.TimeUTC,
              result: "",
              elapsed: elapsed,
              active: CalculateActiveMachining(machineMats),
              tools: toolsAtEnd is null
              || machStart?.ProgramDetails?.ContainsKey(ToolSnapshotUnavailableKey) == true
                ? null
                : ToolSnapshotDiff.Diff(toolsAtStart, toolsAtEnd),
              deleteToolSnapshotsFromCntr: machStart?.Counter,
              pockets: toolsAtEnd,
              foreignId: e.ForeignID,
              extraData: MachineEventDetails(progRev, toolsAtEnd is null)
            );
            CheckForInspections(s, machineMats, e.TimeUTC);
          }
          else
          {
            //TODO: add this with a FAIL result and skip the event in Update Log?
            Log.Warning(
              "Ignoring machine cycle at {time} on pallet {pallet} because it is less than 30 seconds",
              e.TimeUTC,
              translatedPallet
            );
          }

          break;
        }

        case LogCode.StartRotatePalletIntoMachine:
        {
          int mcNum = e.StationNumber;
          if (
            mazakConfig.MachineNumbers != null
            && mcNum > 0
            && mcNum <= mazakConfig.MachineNumbers.Count
          )
          {
            mcNum = mazakConfig.MachineNumbers[mcNum - 1];
          }
          repo.RecordPalletDepartRotaryInbound(
            mats: GetAllMaterialOnPallet(cycle).Select(EventLogMaterial.FromLogMat),
            pallet: eventPallet,
            statName: machGroupName,
            statNum: mcNum,
            timeUTC: e.TimeUTC,
            rotateIntoWorktable: true,
            elapsed: CalculateElapsed(e.TimeUTC, LogType.PalletOnRotaryInbound, cycle, mcNum),
            foreignId: e.ForeignID
          );
          break;
        }

        case LogCode.PalletMoving:
          // Mxx1 is inbound at machine xx, Mxx2 is table at machine xx
          if (
            e.FromPosition != null
            && e.FromPosition.StartsWith("M")
            && e.FromPosition.Length == 4
            && e.FromPosition.EndsWith("1")
          )
          {
            if (
              LastEventWasRotaryDropoff(cycle)
              && int.TryParse(e.FromPosition.Substring(1, 2), out var mcNum)
            )
            {
              if (
                mazakConfig.MachineNumbers != null
                && mcNum > 0
                && mcNum <= mazakConfig.MachineNumbers.Count
              )
              {
                mcNum = mazakConfig.MachineNumbers[mcNum - 1];
              }
              repo.RecordPalletDepartRotaryInbound(
                mats: GetAllMaterialOnPallet(cycle).Select(EventLogMaterial.FromLogMat),
                pallet: eventPallet,
                statName: machGroupName,
                statNum: mcNum,
                rotateIntoWorktable: false,
                timeUTC: e.TimeUTC,
                elapsed: CalculateElapsed(e.TimeUTC, LogType.PalletOnRotaryInbound, cycle, mcNum),
                foreignId: e.ForeignID
              );
            }
          }
          else if (
            e.FromPosition != null
            && e.FromPosition.StartsWith("S")
            && e.FromPosition != "STA"
          )
          {
            if (int.TryParse(e.FromPosition.Substring(1), out var stockerNum))
            {
              repo.RecordPalletDepartStocker(
                mats: GetAllMaterialOnPallet(cycle).Select(EventLogMaterial.FromLogMat),
                pallet: eventPallet,
                stockerNum: stockerNum,
                timeUTC: e.TimeUTC,
                waitForMachine: !cycle.Any(c => c.LogType == LogType.MachineCycle),
                elapsed: CalculateElapsed(e.TimeUTC, LogType.PalletInStocker, cycle, stockerNum),
                foreignId: e.ForeignID
              );
            }
          }
          break;

        case LogCode.PalletMoveComplete:
          // Mxx1 is inbound at machine xx, Mxx2 is table at machine xx
          if (
            e.TargetPosition != null
            && e.TargetPosition.StartsWith("M")
            && e.TargetPosition.Length == 4
            && e.TargetPosition.EndsWith("1")
          )
          {
            if (int.TryParse(e.TargetPosition.Substring(1, 2), out var mcNum))
            {
              if (
                mazakConfig.MachineNumbers != null
                && mcNum > 0
                && mcNum <= mazakConfig.MachineNumbers.Count
              )
              {
                mcNum = mazakConfig.MachineNumbers[mcNum - 1];
              }
              repo.RecordPalletArriveRotaryInbound(
                mats: GetAllMaterialOnPallet(cycle).Select(EventLogMaterial.FromLogMat),
                pallet: eventPallet,
                statName: machGroupName,
                statNum: mcNum,
                timeUTC: e.TimeUTC,
                foreignId: e.ForeignID
              );
            }
          }
          else if (
            e.TargetPosition != null
            && e.TargetPosition.StartsWith("S")
            && e.TargetPosition != "STA"
          )
          {
            if (int.TryParse(e.TargetPosition.Substring(1), out var stockerNum))
            {
              repo.RecordPalletArriveStocker(
                mats: GetAllMaterialOnPallet(cycle).Select(EventLogMaterial.FromLogMat),
                pallet: eventPallet,
                stockerNum: stockerNum,
                waitForMachine: !cycle.Any(c => c.LogType == LogType.MachineCycle),
                timeUTC: e.TimeUTC,
                foreignId: e.ForeignID
              );
            }
          }
          break;
      }

      return true;
    }
    #endregion

    #region Material
    private ImmutableList<PendingMazakVisit> PendingForPallet(int pallet) =>
      pendingVisits.FindAll(pending => pending.Visit.Pallet == pallet);

    private void AnchorPendingVisits(int pallet, long previousCounter)
    {
      foreach (var pending in pendingVisits)
        if (pending.Visit.Pallet == pallet && pending.Visit.PreviousPalletCounter is null)
          pendingVisits = pendingVisits.Replace(
            pending,
            pending with
            {
              Visit = pending.Visit with { PreviousPalletCounter = previousCounter },
            }
          );
    }

    private List<MWI.LogEntry> ReadPalletHistory(int pallet)
    {
      if (pallet <= 0)
        return [];
      var history = MazakMaterialHistory.WithoutStalePalletMaterial(
        repo.CurrentPalletLog(pallet),
        PendingForPallet(pallet)
      );
      return history as List<MWI.LogEntry> ?? history.ToList();
    }

    private List<MWI.LogMaterial> GetAllMaterialOnPallet(IList<MWI.LogEntry> oldEvents)
    {
      var removals = MazakMaterialHistory.LoadRemovalCounters(
        repo,
        oldEvents.SelectMany(e => e.Material).Select(m => m.MaterialID)
      );
      // Actual machining can establish identity when the LOAD was unavailable. It fills only
      // missing identities: an existing LOAD retains its raw face/addressing information.
      return oldEvents
        .Where(e => !e.StartOfCycle && e.LogType is LogType.LoadUnloadCycle or LogType.MachineCycle)
        .OrderBy(e => e.Counter)
        .Aggregate(ImmutableDictionary<long, LogMaterial>.Empty, (current, e) =>
          e.Result == "LOAD" || e.LogType == LogType.MachineCycle
            ? current.SetItems(
              e.Material.Where(m =>
                  e.LogType != LogType.MachineCycle || !current.ContainsKey(m.MaterialID)
                )
                .Where(m =>
                  !MazakMaterialHistory.WasRemovedAfter(removals, m.MaterialID, e.Counter)
                )
                .Select(m => KeyValuePair.Create(m.MaterialID, m))
            )
          : e.Result == "UNLOAD" ? current.RemoveRange(e.Material.Select(m => m.MaterialID))
          : current
        )
        .Values.Where(m => !repo.IsMaterialInQueue(m.MaterialID))
        .OrderBy(m => m.MaterialID)
        .ToList();
    }

    private struct LogMaterialAndPath
    {
      public EventLogMaterial Mat { get; set; }
      public string Unique { get; set; }
      public string PartName { get; set; }
    }

    private List<LogMaterialAndPath> GetMaterialOnPallet(
      LogEntry e,
      IReadOnlyList<MWI.LogEntry> oldEvents
    )
    {
      var pallet = mazakConfig.TranslatePalletNumber(e.Pallet);
      var unknownFaces = MazakMaterialHistory.UnaccountedFaces(
        repo,
        pallet,
        [e.Process],
        PendingForPallet(pallet)
      );
      if (unknownFaces.ContainsKey(e.Process))
        return [];
      FindSchedule(e.FullPartName, e.Process, out string unique, out int numProc, out int jobProc);

      var byMatId = ParseMaterialFromPreviousEvents(
        jobPartName: e.JobPartName,
        proc: jobProc,
        isUnloadEnd: e.Code == LogCode.UnloadEnd,
        oldEvents: oldEvents
      );

      if (GetJob(unique) == null)
      {
        unique = "";
      }

      var ret = new List<LogMaterialAndPath>();

      for (int i = 1; i <= e.FixedQuantity; i += 1)
      {
        if (byMatId.Count > 0)
        {
          ret.Add(
            new LogMaterialAndPath()
            {
              Mat = byMatId.GetValueAtIndex(0),
              PartName = e.JobPartName,
              Unique = unique,
            }
          );
          byMatId.RemoveAt(0);
        }
        else
        {
          //something went wrong, must create material
          ret.Add(
            new LogMaterialAndPath()
            {
              Mat = new EventLogMaterial()
              {
                MaterialID = repo.AllocateMaterialIDAndGenerateSerial(
                  unique,
                  e.JobPartName,
                  numProc,
                  e.TimeUTC,
                  out var _
                ),
                Process = jobProc,
                Face = e.Process,
              },
              PartName = e.JobPartName,
              Unique = unique,
            }
          );

          Log.Warning(
            "When attempting to find material for event {@event} on unique {unique}, there was no previous cycles with material on face",
            e,
            unique
          );
        }
      }

      foreach (var m in ret)
      {
        repo.RecordPathForProcess(m.Mat.MaterialID, m.Mat.Process, path: 1);
      }

      return ret;
    }

    private SortedList<long, EventLogMaterial> ParseMaterialFromPreviousEvents(
      string jobPartName,
      int proc,
      bool isUnloadEnd,
      IReadOnlyList<MWI.LogEntry> oldEvents
    )
    {
      var byMatId = new SortedList<long, EventLogMaterial>();
      var removals = MazakMaterialHistory.LoadRemovalCounters(
        repo,
        oldEvents.SelectMany(e => e.Material).Select(m => m.MaterialID)
      );

      for (int i = oldEvents.Count - 1; i >= 0; i -= 1)
      {
        // When looking for material for an unload event, we want to skip over load events,
        // since an ending load event might have come through with the new material id that is loaded.
        if (isUnloadEnd && oldEvents[i].Result == "LOAD")
        {
          continue;
        }

        // material can be queued if it is removed by the operator from the pallet, which is
        // detected in CheckPalletStatusMatchesLogs() below
        if (oldEvents[i].Material.Any(m => repo.IsMaterialInQueue(m.MaterialID)))
        {
          continue;
        }

        foreach (LogMaterial mat in oldEvents[i].Material)
        {
          if (
            mat.PartName == jobPartName
            && mat.Process == proc
            && mat.MaterialID >= 0
            && !MazakMaterialHistory.WasRemovedAfter(removals, mat.MaterialID, oldEvents[i].Counter)
            && !byMatId.ContainsKey(mat.MaterialID)
          )
          {
            byMatId[mat.MaterialID] = new EventLogMaterial()
            {
              MaterialID = mat.MaterialID,
              Process = proc,
              Face = proc,
            };
          }
        }
      }

      return byMatId;
    }

    private List<MaterialToLoadOntoFace> FindMatToLoad(
      IEnumerable<LogEntry> events,
      List<MWI.LogEntry> oldPalEvents
    )
    {
      var toLoad = new List<MaterialToLoadOntoFace>();

      foreach (var e in events)
      {
        if (e.Code != LogCode.LoadEnd)
          continue;

        int fixQty = e.FixedQuantity;
        FindSchedule(
          e.FullPartName,
          e.Process,
          out string unique,
          out int numProc,
          out int jobProc
        );

        Log.Debug(
          "Found job {unique} with number of procs {numProc} and job proc {jobProc}",
          unique,
          numProc,
          jobProc
        );

        Job job = string.IsNullOrEmpty(unique) ? null : GetJob(unique);
        if (job == null)
        {
          Log.Warning("Unable to find job for load {@pending} with unique {@uniq}", e, unique);
          unique = "";
        }

        var mats = ImmutableList.CreateBuilder<long>();
        var processInfo =
          job != null && jobProc > 0 && jobProc <= job.Processes.Count
            ? job.Processes[jobProc - 1]
            : null;
        var pathInfo = processInfo?.Paths.Count > 0 ? processInfo.Paths[0] : null;
        var inputQueue = pathInfo?.InputQueue;
        if (!string.IsNullOrEmpty(inputQueue))
        {
          var info = job.Processes[jobProc - 1].Paths[0];
          // search input queue for material
          Log.Debug(
            "Searching queue {queue} for {unique}-{proc} to load",
            info.InputQueue,
            unique,
            jobProc
          );

          var qs = MazakQueues.QueuedMaterialForLoading(
            job.UniqueStr,
            repo.GetMaterialInQueueByUnique(info.InputQueue, job.UniqueStr),
            jobProc
          );

          if (fixQty <= qs.Count)
          {
            // enough already assigned, use them
            mats.AddRange(qs.Take(fixQty).Select(qmat => qmat.MaterialID));
          }
          else
          {
            // add everything already assigned (if any)
            mats.AddRange(qs.Select(qmat => qmat.MaterialID));

            // first, try assigning any castings
            if (jobProc == 1)
            {
              mats.AddRange(
                repo.AllocateCastingsInQueue(
                  queue: job.Processes[0].Paths[0].InputQueue,
                  casting: job.Processes[0].Paths[0].Casting ?? job.PartName,
                  unique: job.UniqueStr,
                  part: job.PartName,
                  proc1Path: 1,
                  numProcesses: job.Processes.Count,
                  count: fixQty - mats.Count,
                  timeUTC: e.TimeUTC
                )
              );
            }

            // if there are still not enough, create them
            if (mats.Count < fixQty)
            {
              Log.Warning(
                "Not enough material in queue {queue} for {part}-{proc}, creating new material for {@pending}",
                info.InputQueue,
                e.FullPartName,
                e.Process,
                e
              );
              for (int i = mats.Count + 1; i <= fixQty; i++)
              {
                mats.Add(
                  repo.AllocateMaterialIDAndGenerateSerial(
                    unique,
                    e.JobPartName,
                    numProc,
                    e.TimeUTC,
                    out var _
                  )
                );
              }
            }
          }
        }
        else if (jobProc == 1)
        {
          // no input queue so just create new material
          Log.Debug("Creating new material for unique {unique} process 1", unique);
          for (int i = 1; i <= fixQty; i += 1)
          {
            var mid = repo.AllocateMaterialIDAndGenerateSerial(
              unique,
              e.JobPartName,
              numProc,
              e.TimeUTC,
              out var _
            );
            if (!string.IsNullOrEmpty(job?.ProvisionalWorkorderId))
            {
              repo.RecordWorkorderForMaterialID(
                new EventLogMaterial()
                {
                  MaterialID = mid,
                  Process = 0,
                  Face = 0,
                },
                job.ProvisionalWorkorderId,
                e.TimeUTC
              );
            }
            mats.Add(mid);
          }
        }
        else
        {
          // search on pallet in the previous process for material
          Log.Debug(
            "Searching on pallet for unique {unique} process {proc} to load into process {proc}",
            unique,
            jobProc - 1,
            jobProc
          );
          var byMatId = ParseMaterialFromPreviousEvents(
            jobPartName: e.JobPartName,
            proc: jobProc - 1,
            isUnloadEnd: false,
            oldEvents: oldPalEvents
          );
          for (int i = 1; i <= fixQty; i += 1)
          {
            if (byMatId.Count > 0)
            {
              var old = byMatId.GetValueAtIndex(0);
              byMatId.RemoveAt(0);
              mats.Add(old.MaterialID);
            }
            else
            {
              //something went wrong, must create material
              mats.Add(
                repo.AllocateMaterialIDAndGenerateSerial(
                  unique,
                  e.JobPartName,
                  numProc,
                  e.TimeUTC,
                  out var _
                )
              );

              Log.Warning(
                "Could not find material for previous process {proc}, creating new material for {@event}",
                jobProc - 1,
                e
              );
            }
          }
        }

        toLoad.Add(
          new MaterialToLoadOntoFace()
          {
            MaterialIDs = mats.ToImmutable(),
            Process = jobProc,
            FaceNum = e.Process,
            Path = 1,
            ActiveOperationTime = CalculateActiveLoadTime(job, jobProc, e.FixedQuantity),
            ForeignID = e.ForeignID,
          }
        );
      }

      return toLoad;
    }

    private List<MaterialToUnloadFromFace> FindMatToUnload(
      IEnumerable<LogEntry> events,
      List<MWI.LogEntry> oldEvents
    )
    {
      var ret = new List<MaterialToUnloadFromFace>();

      foreach (var e in events)
      {
        if (e.Code != LogCode.UnloadEnd)
          continue;

        var mats = GetMaterialOnPallet(e, oldEvents);
        var unloadProcess = mats.Count > 0 ? mats[0].Mat.Process : e.Process;

        var matToQueue = ImmutableDictionary.CreateBuilder<long, UnloadDestination>();
        var unresolvedBasketMaterial = new List<long>();

        foreach (var mat in mats)
        {
          var signalQuarantine = oldEvents.LastOrDefault(e =>
            e.LogType == LogType.SignalQuarantine
            && e.Material.Any(m => m.MaterialID == mat.Mat.MaterialID)
          );

          if (signalQuarantine != null)
          {
            matToQueue[mat.Mat.MaterialID] = new UnloadDestination()
            {
              Queue = signalQuarantine.LocationName ?? fmsSettings.QuarantineQueue,
            };
          }
          else
          {
            Job job = GetJob(mat.Unique);

            if (job != null)
            {
              var process = job.Processes[mat.Mat.Process - 1];
              // An output queue is downstream of basket handling, not a substitute for an
              // unresolved basket destination. Keep the real unload without inventing supply.
              var basketUnload = process.BasketUnloadStations?.Count > 0;
              var q = basketUnload ? fmsSettings.QuarantineQueue : process.Paths[0].OutputQueue;
              if (basketUnload)
                unresolvedBasketMaterial.Add(mat.Mat.MaterialID);
              if (
                !string.IsNullOrEmpty(q)
                && (
                  basketUnload
                  || fmsSettings.Queues.ContainsKey(q)
                  || fmsSettings.ExternalQueues.ContainsKey(q)
                )
              )
              {
                matToQueue[mat.Mat.MaterialID] = new UnloadDestination() { Queue = q };
              }
              else
              {
                matToQueue[mat.Mat.MaterialID] = null;
              }
            }
            else
            {
              matToQueue[mat.Mat.MaterialID] = null;
            }
          }
        }

        if (unresolvedBasketMaterial.Count > 0)
          Log.Warning(
            "Unresolved basket handoff for Mazak unload {ForeignID}, pallet {Pallet}, process {Process}, material {@MaterialIDs}; using exception queue {Queue} (no destination if unconfigured)",
            e.ForeignID,
            mazakConfig.TranslatePalletNumber(e.Pallet),
            unloadProcess,
            unresolvedBasketMaterial,
            fmsSettings.QuarantineQueue
          );

        ret.Add(
          new MaterialToUnloadFromFace()
          {
            MaterialIDToDestination = matToQueue.ToImmutable(),
            Process = unloadProcess,
            FaceNum = e.Process,
            ActiveOperationTime = CalculateActiveUnloadTime(mats),
            ForeignID = e.ForeignID,
            AdditionalData =
              unresolvedBasketMaterial.Count > 0
                ? ImmutableDictionary<string, string>.Empty.Add("unresolved-basket-handoff", "true")
                : null,
          }
        );
      }

      return ret;
    }

    public void FindSchedule(
      string mazakPartName,
      int proc,
      out string unique,
      out int numProc,
      out int jobProc
    )
    {
      unique = "";
      numProc = proc;
      jobProc = proc;
      foreach (var schRow in mazakData.Schedules)
      {
        if (schRow.PartName == mazakPartName && !string.IsNullOrEmpty(schRow.Comment))
        {
          var scheduleComment = MazakPart.ParseCommentInfo(schRow.Comment);
          unique = scheduleComment.Unique;
          if (scheduleComment.IsSplit)
          {
            jobProc = scheduleComment.FmsProcess;
            var jobForCount = repo.LoadJob(scheduleComment.Unique);
            if (jobForCount == null)
            {
              Log.Warning(
                "Split schedule job {unique} not found in database; process count is unreliable and defaults to 1",
                scheduleComment.Unique
              );
            }
            numProc = jobForCount?.Processes.Count ?? 1;
          }
          else
          {
            numProc = schRow.Processes.Count;
            if (numProc < proc)
              numProc = proc;
          }
          return;
        }
      }
    }
    #endregion

    #region Compare Status With Events
    private bool CheckPalletStatusMatchesLogs()
    {
      if (string.IsNullOrEmpty(fmsSettings.QuarantineQueue))
        return false;

      bool matMovedToQueue = false;
      foreach (var pal in mazakData.PalletPositions.Where(p => !p.PalletPosition.StartsWith("LS")))
      {
        var pallet = mazakConfig.TranslatePalletNumber(pal.PalletNumber);
        if (mazakConfig.CanQuarantineMissingMaterial?.Invoke(pallet) == false)
          continue;
        var oldEvts = ReadPalletHistory(pallet);

        // start with everything on the pallet
        List<LogMaterial> matsOnPal = GetAllMaterialOnPallet(oldEvts);

        foreach (
          var st in mazakData.PalletSubStatuses.Where(s => s.PalletNumber == pal.PalletNumber)
        )
        {
          // remove material from matsOnPal that matches this PalletSubStatus
          var sch = mazakData.Schedules.FirstOrDefault(s => s.Id == st.ScheduleID);
          if (sch == null)
            continue;
          var scheduleComment = MazakPart.ParseCommentInfo(sch.Comment);
          if (!scheduleComment.HasUnique)
            continue;
          var unique = scheduleComment.Unique;
          var fmsProc = scheduleComment.JobProcessForMazakProcess(st.PartProcessNumber);

          var matchingMats = matsOnPal
            .Where(m => m.JobUniqueStr == unique && m.Process == fmsProc)
            .ToList();

          if (matchingMats.Count < st.FixQuantity)
          {
            Log.Warning("Pallet {@pal} has material assigned, but no load event", st);
          }
          else
          {
            foreach (var mat in matchingMats)
              matsOnPal.Remove(mat);
          }
        }

        // anything left in matsOnPal disappeared from PalletSubStatuses so should be quarantined
        foreach (var extraMat in matsOnPal)
        {
          repo.RecordAddMaterialToQueue(
            mat: new EventLogMaterial()
            {
              MaterialID = extraMat.MaterialID,
              Process = extraMat.Process,
              Face = 0,
            },
            queue: fmsSettings.QuarantineQueue,
            position: -1,
            operatorName: null,
            reason: MazakMaterialHistory.MissingMaterialReason
          );
          matMovedToQueue = true;
        }
      }

      return matMovedToQueue;
    }
    #endregion

    #region Elapsed
    private static bool LastEventWasRotaryDropoff(IList<MWI.LogEntry> oldEvents)
    {
      var lastWasDropoff = false;
      foreach (var e in oldEvents)
      {
        if (e.LogType == LogType.PalletOnRotaryInbound && e.StartOfCycle)
        {
          lastWasDropoff = true;
        }
        else if (e.LogType == LogType.PalletOnRotaryInbound && !e.StartOfCycle)
        {
          lastWasDropoff = false;
        }
        else if (e.LogType == LogType.MachineCycle)
        {
          lastWasDropoff = false;
        }
      }
      return lastWasDropoff;
    }

    private static MWI.LogEntry FindMachineStart(
      LogEntry e,
      IList<MWI.LogEntry> oldEvents,
      int statNum
    )
    {
      return oldEvents.LastOrDefault(old =>
        old.LogType == LogType.MachineCycle && old.StartOfCycle && old.LocationNum == statNum
      );
    }

    private static TimeSpan CalculateElapsed(
      DateTime eventTime,
      LogType code,
      IList<MWI.LogEntry> oldEvents,
      int statNum
    )
    {
      for (int i = oldEvents.Count - 1; i >= 0; i -= 1)
      {
        var ev = oldEvents[i];
        if (ev.LogType == code && ev.LocationNum == statNum)
        {
          if (ev.StartOfCycle)
            return eventTime.Subtract(ev.EndTimeUTC);
          break;
        }
      }
      return TimeSpan.Zero;
    }

    private TimeSpan CalculateActiveMachining(IEnumerable<LogMaterialAndPath> mats)
    {
      TimeSpan total = TimeSpan.Zero;
      //for now, assume only one stop per process and each path is the same time
      var procs = mats.Select(m => new { Unique = m.Unique, Process = m.Mat.Process }).Distinct();
      foreach (var proc in procs)
      {
        var job = GetJob(proc.Unique);
        if (job == null)
          continue;
        var stop = job.Processes[proc.Process - 1].Paths[0].Stops.FirstOrDefault();
        if (stop == null)
          continue;
        total += stop.ExpectedCycleTime;
      }

      return total;
    }

    private static TimeSpan CalculateActiveLoadTime(Job job, int jobProc, int fixedQuantity)
    {
      if (job == null)
        return TimeSpan.Zero;
      return TimeSpan.FromTicks(
        job.Processes[jobProc - 1].Paths[0].ExpectedLoadTime.Ticks * fixedQuantity
      );
    }

    private TimeSpan CalculateActiveUnloadTime(IEnumerable<LogMaterialAndPath> mats)
    {
      var ticks = mats.Select(m =>
        {
          var job = GetJob(m.Unique);
          if (job == null)
            return TimeSpan.Zero;
          return job.Processes[m.Mat.Process - 1].Paths[0].ExpectedUnloadTime;
        })
        .Select(t => t.Ticks)
        .Sum();
      return TimeSpan.FromTicks(ticks);
    }
    #endregion

    #region Programs, Inspections, and Tools
    private void LookupProgram(
      IReadOnlyList<LogMaterialAndPath> mats,
      LogEntry e,
      out string progName,
      out long? rev
    )
    {
      if (LookupProgramFromJob(mats, e, out progName, out rev))
      {
        // ok, just return
        return;
      }
      else if (LookupProgramFromMazakDb(e, out progName, out rev))
      {
        // ok, just return
        return;
      }
      else
      {
        progName = e.Program;
        rev = null;
        return;
      }
    }

    private bool LookupProgramFromJob(
      IReadOnlyList<LogMaterialAndPath> mats,
      LogEntry e,
      out string progName,
      out long? rev
    )
    {
      progName = null;
      rev = null;

      if (mats.Count == 0)
        return false;
      ;

      var firstMat = mats.FirstOrDefault();
      if (string.IsNullOrEmpty(firstMat.Unique) || firstMat.Mat == null)
        return false;

      var job = GetJob(firstMat.Unique);
      if (job == null)
        return false;

      var stop = job.Processes[firstMat.Mat.Process - 1].Paths[0].Stops.FirstOrDefault();
      if (stop != null && !string.IsNullOrEmpty(stop.Program))
      {
        progName = stop.Program;
        rev = stop.ProgramRevision;
        return true;
      }

      return false;
    }

    private bool LookupProgramFromMazakDb(LogEntry entry, out string progName, out long? rev)
    {
      progName = null;
      rev = null;

      var part = mazakData.Parts?.FirstOrDefault(p => p.PartName == entry.FullPartName);
      if (part == null)
        return false;

      var proc = part.Processes?.FirstOrDefault(p => p.ProcessNumber == entry.Process);
      if (proc == null)
        return false;

      if (string.IsNullOrEmpty(proc.MainProgram))
        return false;

      progName = proc.MainProgram;
      rev = null;
      return true;
    }

    private void CheckForInspections(
      MWI.LogEntry cycle,
      IEnumerable<LogMaterialAndPath> mats,
      DateTime timeUTC
    )
    {
      foreach (LogMaterialAndPath mat in mats)
      {
        if (mat.Mat.MaterialID < 0 || mat.Unique == null || mat.Unique == "")
        {
          Log.Debug(
            "HandleMachiningCompleted: Skipping material id "
              + mat.Mat.MaterialID.ToString()
              + " part "
              + mat.PartName
              + " because the job unique string is empty"
          );
          continue;
        }

        var job = GetJob(mat.Unique);
        if (job == null)
        {
          Log.Debug("Couldn't find job for material {uniq}", mat.Unique);
          continue;
        }

        var insps = job.Processes[mat.Mat.Process - 1].Paths[0].Inspections;
        if (insps != null && insps.Count > 0)
        {
          repo.MakeInspectionDecisions(mat.Mat.MaterialID, mat.Mat.Process, insps, timeUTC);
          Log.Debug(
            "Making inspection decision for "
              + string.Join(",", insps.Select(x => x.InspectionType))
              + " material "
              + mat.Mat.MaterialID.ToString()
              + " proc "
              + mat.Mat.Process.ToString()
              + " completed at time "
              + cycle.EndTimeUTC.ToLocalTime().ToString()
              + " on pallet "
              + cycle.Pallet.ToString()
              + " part "
              + mat.PartName
          );
        }
      }
    }

    private static ImmutableDictionary<string, string> MachineEventDetails(
      long? programRevision,
      bool toolsUnavailable
    )
    {
      var details = ImmutableDictionary<string, string>.Empty;
      if (programRevision is { } revision)
        details = details.Add("ProgramRevision", revision.ToString());
      if (toolsUnavailable)
        details = details.Add(ToolSnapshotUnavailableKey, "true");
      return details.IsEmpty ? null : details;
    }

    private IEnumerable<ToolSnapshot> ToolsToSnapshot(int machine, IEnumerable<ToolPocketRow> tools)
    {
      if (tools == null)
        return null;
      return tools
        .Where(t =>
          t.MachineNumber == machine
          && (t.IsToolDataValid ?? false)
          && t.PocketNumber.HasValue
          && !string.IsNullOrEmpty(t.GroupNo)
        )
        .Select(t =>
        {
          var toolName = t.GroupNo;
          if (mazakConfig != null && mazakConfig.ExtractToolName != null)
          {
            toolName = mazakConfig.ExtractToolName(t);
          }
          return new ToolSnapshot()
          {
            ToolName = toolName,
            Pocket = t.PocketNumber.Value,
            CurrentUse = TimeSpan.FromSeconds(t.LifeUsed ?? 0),
            TotalLifeTime = TimeSpan.FromSeconds(t.LifeSpan ?? 0),
            Serial = null,
            CurrentUseCount = null,
            TotalLifeCount = null,
          };
        })
        .ToList();
    }

    #endregion
  }
}
