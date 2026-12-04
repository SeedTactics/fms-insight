/* Copyright (c) 2021, John Lenz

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

#nullable disable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace BlackMaple.MachineFramework
{
  public sealed record JobProductionSummary
  {
    public required ImmutableHashSet<long> AutomationEntryMaterialIds { get; init; }
    public required ImmutableDictionary<(int Process, int Path), int> Completed { get; init; }
    public required DateTime? LastLoadUnloadTime { get; init; }
    public required DateTime? LastUnloadTime { get; init; }
  }

  public interface IRepository : IDisposable
  {
    RepositoryConfig RepoConfig { get; }

    // --------------------------------------------------------------------------------
    // Loading Events
    // --------------------------------------------------------------------------------
    IEnumerable<LogEntry> GetRecentLog(
      long lastSeenCounter,
      DateTime? expectedEndUTCofLastSeen = null
    );
    IEnumerable<LogEntry> GetLogEntries(DateTime startUTC, DateTime endUTC);
    IEnumerable<LogEntry> GetLogOfAllCompletedParts(DateTime startUTC, DateTime endUTC);
    IEnumerable<LogEntry> GetLogForJobUnique(string jobUnique);
    JobProductionSummary GetJobProductionSummary(string jobUnique);
    IEnumerable<LogEntry> CompletedUnloadsSince(long counter);
    IEnumerable<LogEntry> GetLogForMaterial(long materialID, bool includeInvalidatedCycles = true);
    IEnumerable<LogEntry> GetLogForMaterial(
      IEnumerable<long> materialIDs,
      bool includeInvalidatedCycles = true
    );
    IEnumerable<LogEntry> GetLogForSerial(string serial);
    IEnumerable<LogEntry> GetLogForWorkorder(string workorder);
    ImmutableList<LogEntry> GetPalletLogEntries(int pallet, LogType type, string result);
    bool PalletFaceLoadedAfter(int pallet, int face, long counter);
    List<LogEntry> CurrentPalletLog(int pallet, bool includeLastPalletCycleEvt = false);
    List<LogEntry> CurrentBasketLog(int basketId, bool includeLastCycleEvt = false);

    [return: MaybeNull]
    BasketContents GetBasketContents(int basketId);

    IEnumerable<ToolSnapshot> ToolPocketSnapshotForCycle(long counter);
    bool CycleExists(DateTime endUTC, int pal, LogType logTy, string locName, int locNum);
    ImmutableList<ActiveWorkorder> GetActiveWorkorder(string workorder);
    ImmutableList<ActiveWorkorder> GetActiveWorkorders(
      IReadOnlySet<string> additionalWorkorders = null
    );
    ImmutableSortedSet<string> GetWorkordersForUnique(string jobUnique);
    DateTime MaxLogDate();
    string MaxForeignID(); // WARNING: uses sqlite default string collate (binary), not lexicographic
    string MaxForeignIDInRange(string lowerBound, string upperBound); // WARNING: uses sqlite default string collate (binary), not lexicographic
    string ForeignIDForCounter(long counter);
    string OriginalMessageByForeignID(string foreignID);

    // Most recent refers to event Counter, not time
    LogEntry MostRecentLogEntryForForeignID(string foreignID);
    ImmutableList<LogEntry> GetLogEntriesForForeignID(string foreignID);
    LogEntry MostRecentLogEntryLessOrEqualToForeignID(string foreignID); // WARNING: uses sqlite default string collate (binary), not lexicographic

    // --------------------------------------------------------------------------------
    // Adding Events
    // --------------------------------------------------------------------------------
    // foreignId identifies the external message, observation, command, or source operation that
    // caused an event. One external input may generate several log events, so foreignId is not
    // necessarily unique and does not itself provide an idempotency contract.
    //
    // APIs that accept an explicit idempotency key define their retry behavior separately.
    LogEntry RecordLoadStart(
      IEnumerable<EventLogMaterial> mats,
      int pallet,
      int lulNum,
      DateTime timeUTC,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordUnloadStart(
      IEnumerable<EventLogMaterial> mats,
      int pallet,
      int lulNum,
      DateTime timeUTC,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordBasketLoadBegin(
      IEnumerable<EventLogMaterial> mats,
      int basketId,
      int lulNum,
      DateTime timeUTC,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordBasketUnloadBegin(
      IEnumerable<EventLogMaterial> mats,
      int basketId,
      int lulNum,
      DateTime timeUTC,
      string foreignId = null,
      string originalMessage = null
    );

    // RecordPartialLoadUnload is for partial pallet <-> queue or pallet <-> basket events.
    // The phrases load and unload in this method refer to the pallet, so toLoad is material
    // being loaded onto the pallet.  Material here must later be passed to `RecordLoadUnloadComplete`.
    IEnumerable<LogEntry> RecordPartialLoadUnload(
      IReadOnlyList<MaterialToLoadOntoFace> toLoad,
      IReadOnlyList<MaterialToUnloadFromFace> toUnload,
      int lulNum,
      int pallet,
      TimeSpan totalElapsed,
      DateTime timeUTC,
      IReadOnlyDictionary<string, string> externalQueues,
      PalletBasketLoadUnloadCompletion palletBasketCompletion = null
    );

    // The main method for recording a completed pallet load/unload, which combines
    // pallet <-> queue and pallet <-> basket operations along with any previously
    // recorded partial options in calls to `RecordPartialLoadUnload`. This emits pallet cycle
    // events. Basket transfer events and basket cycle boundaries are emitted only from the
    // optional explicit basket completion.
    IEnumerable<LogEntry> RecordLoadUnloadComplete(
      IReadOnlyList<MaterialToLoadOntoFace> toLoad,
      IReadOnlyList<EventLogMaterial> previouslyLoaded,
      IReadOnlyList<MaterialToUnloadFromFace> toUnload,
      IReadOnlyList<EventLogMaterial> previouslyUnloaded,
      int lulNum,
      int pallet,
      TimeSpan totalElapsed,
      DateTime timeUTC,
      IReadOnlyDictionary<string, string> externalQueues,
      PalletBasketLoadUnloadCompletion palletBasketCompletion = null
    );

    // Atomically records one completed basket-station operation. Each transfer names the physical
    // basket it changes. Queue changes, operation timing, transfer events, and basket contents are committed
    // under one idempotency key. An identical retry returns the original event group; changed
    // durable input, including foreignId and originalMessage, throws ConflictRequestException.
    // timeUTC is intentionally excluded from retry comparison. Cycle-boundary events record lulNum
    // as their location number.
    //
    // totalElapsed is apportioned among transfers in proportion to ActiveOperationTime when every
    // transfer has a positive expected time. Otherwise, it is apportioned by material count.
    //
    // Local queue changes are part of the database transaction. Delivery to a configured external
    // queue is best-effort after commit and is not covered by the atomic retry contract.
    IEnumerable<LogEntry> RecordBasketStationOperation(
      BasketStationOperation operation,
      int lulNum,
      TimeSpan totalElapsed,
      DateTime timeUTC,
      IReadOnlyDictionary<string, string> externalQueues,
      string idempotencyKey,
      string foreignId = null,
      string originalMessage = null
    );

    /// <summary>
    /// Atomically applies exact current-content changes to one or more numbered baskets. The
    /// expected contents provide optimistic concurrency; identical retries under one idempotency
    /// key have no additional effect and changed reuse throws <see cref="ConflictRequestException"/>.
    /// </summary>
    void RecordBasketContentsOperation(
      BasketContentsOperation operation,
      string idempotencyKey,
      string foreignId = null,
      string originalMessage = null
    );

    IEnumerable<LogEntry> RecordEmptyPallet(
      int pallet,
      DateTime timeUTC,
      string foreignId = null,
      bool palletEnd = false
    );
    LogEntry RecordManualWorkAtLULStart(
      IEnumerable<EventLogMaterial> mats,
      int pallet,
      int lulNum,
      DateTime timeUTC,
      string operationName,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordManualWorkAtLULEnd(
      IEnumerable<EventLogMaterial> mats,
      int pallet,
      int lulNum,
      DateTime timeUTC,
      TimeSpan elapsed,
      TimeSpan active,
      string operationName,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordMachineStart(
      IEnumerable<EventLogMaterial> mats,
      int pallet,
      string statName,
      int statNum,
      string program,
      DateTime timeUTC,
      IDictionary<string, string> extraData = null,
      IEnumerable<ToolSnapshot> pockets = null,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordMachineEnd(
      IEnumerable<EventLogMaterial> mats,
      int pallet,
      string statName,
      int statNum,
      string program,
      string result,
      DateTime timeUTC,
      TimeSpan elapsed,
      TimeSpan active,
      IDictionary<string, string> extraData = null,
      ImmutableList<ToolUse> tools = null,
      IEnumerable<ToolSnapshot> pockets = null,
      long? deleteToolSnapshotsFromCntr = null,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordPalletArriveRotaryInbound(
      IEnumerable<EventLogMaterial> mats,
      int pallet,
      string statName,
      int statNum,
      DateTime timeUTC,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordPalletDepartRotaryInbound(
      IEnumerable<EventLogMaterial> mats,
      int pallet,
      string statName,
      int statNum,
      DateTime timeUTC,
      TimeSpan elapsed,
      bool rotateIntoWorktable,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordPalletArriveStocker(
      IEnumerable<EventLogMaterial> mats,
      int pallet,
      int stockerNum,
      DateTime timeUTC,
      bool waitForMachine,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordPalletDepartStocker(
      IEnumerable<EventLogMaterial> mats,
      int pallet,
      int stockerNum,
      DateTime timeUTC,
      bool waitForMachine,
      TimeSpan elapsed,
      string foreignId = null,
      string originalMessage = null
    );
    LogEntry RecordSerialForMaterialID(
      EventLogMaterial mat,
      string serial,
      DateTime timeUTC,
      string foreignID = null,
      string originalMessage = null
    );
    LogEntry RecordSerialForMaterialID(
      long materialID,
      int proc,
      string serial,
      DateTime timeUTC,
      string foreignID = null,
      string originalMessage = null
    );
    LogEntry RecordWorkorderForMaterialID(long materialID, int proc, string workorder);
    LogEntry RecordWorkorderForMaterialID(EventLogMaterial mat, string workorder);
    LogEntry RecordWorkorderForMaterialID(
      EventLogMaterial mat,
      string workorder,
      DateTime recordUtc
    );
    LogEntry RecordInspectionCompleted(
      EventLogMaterial mat,
      int inspectionLocNum,
      string inspectionType,
      bool success,
      IDictionary<string, string> extraData,
      TimeSpan elapsed,
      TimeSpan active
    );
    LogEntry RecordInspectionCompleted(
      EventLogMaterial mat,
      int inspectionLocNum,
      string inspectionType,
      bool success,
      IDictionary<string, string> extraData,
      TimeSpan elapsed,
      TimeSpan active,
      DateTime inspectTimeUTC
    );
    LogEntry RecordInspectionCompleted(
      long materialID,
      int process,
      int inspectionLocNum,
      string inspectionType,
      bool success,
      IDictionary<string, string> extraData,
      TimeSpan elapsed,
      TimeSpan active
    );
    LogEntry RecordCloseoutCompleted(
      long materialID,
      int process,
      int locNum,
      string closeoutType,
      bool success,
      IDictionary<string, string> extraData,
      TimeSpan elapsed,
      TimeSpan active
    );
    LogEntry RecordCloseoutCompleted(
      EventLogMaterial mat,
      int locNum,
      string closeoutType,
      bool success,
      IDictionary<string, string> extraData,
      TimeSpan elapsed,
      TimeSpan active
    );
    LogEntry RecordCloseoutCompleted(
      EventLogMaterial mat,
      int locNum,
      string closeoutType,
      bool success,
      IDictionary<string, string> extraData,
      TimeSpan elapsed,
      TimeSpan active,
      DateTime completeTimeUTC
    );
    LogEntry RecordWorkorderComment(
      string workorder,
      string comment,
      string operName,
      DateTime? timeUTC = null
    );
    IEnumerable<LogEntry> RecordAddMaterialToQueue(
      EventLogMaterial mat,
      string queue,
      int position,
      string operatorName,
      string reason,
      DateTime? timeUTC = null
    );
    IEnumerable<LogEntry> RecordAddMaterialToQueue(
      long matID,
      int process,
      string queue,
      int position,
      string operatorName,
      string reason,
      DateTime? timeUTC = null
    );
    IEnumerable<LogEntry> RecordRemoveMaterialFromAllQueues(
      EventLogMaterial mat,
      string operatorName = null,
      DateTime? timeUTC = null
    );
    IEnumerable<LogEntry> RecordRemoveMaterialFromAllQueues(
      long matID,
      int process,
      string operatorName = null,
      DateTime? timeUTC = null
    );
    IEnumerable<LogEntry> BulkRemoveMaterialFromAllQueues(
      IEnumerable<long> matIds,
      string operatorName = null,
      string reason = null,
      DateTime? timeUTC = null
    );
    IEnumerable<LogEntry> QuarantineQueuedMaterial(
      long matId,
      string quarantineQueue,
      string operatorName = null,
      string reason = null,
      DateTime? timeUTC = null
    );
    LogEntry RecordGeneralMessage(
      EventLogMaterial mat,
      string program,
      string result,
      int pallet = 0,
      DateTime? timeUTC = null,
      string foreignId = null,
      string originalMessage = null,
      IDictionary<string, string> extraData = null
    );
    LogEntry RecordGeneralMessage(
      IEnumerable<EventLogMaterial> mats,
      string program,
      string result,
      int pallet = 0,
      DateTime? timeUTC = null,
      string foreignId = null,
      string originalMessage = null,
      IDictionary<string, string> extraData = null
    );
    LogEntry RecordOperatorNotes(long materialId, int process, string notes, string operatorName);
    LogEntry RecordOperatorNotes(
      long materialId,
      int process,
      string notes,
      string operatorName,
      DateTime? timeUtc
    );
    LogEntry SignalMaterialForQuarantine(
      EventLogMaterial mat,
      int pallet,
      string queue,
      string operatorName,
      string reason,
      DateTime? timeUTC = null,
      string foreignId = null,
      string originalMessage = null,
      ImmutableDictionary<string, string> extraData = null
    );

    /// Invalidates the selected material's latest valid process and its machining group. Earlier
    /// processes require subsequent actions after the latest process has been invalidated.
    IEnumerable<LogEntry> InvalidatePalletCycle(
      long matId,
      int process,
      string operatorName,
      DateTime? timeUTC = null,
      Action<ImmutableList<EventLogMaterial>> validateAffectedMaterials = null
    );

    /// Changes the assignment after invalidating process 1 or raw process-0 queue history. Any
    /// later valid process must first be invalidated through separate latest-process actions.
    IEnumerable<LogEntry> InvalidateAndChangeAssignment(
      long matId,
      string operatorName,
      string changeJobUniqueTo,
      string changePartNameTo,
      int changeNumProcessesTo,
      DateTime? timeUTC = null,
      Action<ImmutableList<EventLogMaterial>> validateAffectedMaterials = null
    );
    LogEntry CreateRebooking(
      string bookingId,
      string partName,
      int qty = 1,
      string notes = null,
      int? priority = null,
      string workorder = null,
      DateTime? timeUTC = null
    );
    LogEntry CancelRebooking(string bookingId, DateTime? timeUTC = null);
    Rebooking LookupRebooking(string bookingId);

    // --------------------------------------------------------------------------------
    // Material IDs
    // --------------------------------------------------------------------------------
    long AllocateMaterialID(string unique, string part, int numProc);

    /// <summary>
    /// Returns the originally allocated IDs in request order with their current material details.
    /// An unknown key returns an empty list.
    /// </summary>
    ImmutableList<MaterialDetails> LoadMaterialAllocation(string idempotencyKey);

    /// <summary>
    /// Allocates a batch of ordinary sequential material IDs exactly once. An identical retry
    /// returns the original allocation in request order; changed material details throw
    /// <see cref="ConflictRequestException"/>.
    /// </summary>
    ImmutableList<MaterialDetails> AllocateMaterialIDs(
      ImmutableList<MaterialToAllocate> material,
      string idempotencyKey
    );
    long AllocateMaterialIDAndGenerateSerial(
      string unique,
      string part,
      int numProc,
      DateTime timeUTC,
      out LogEntry serialLogEntry,
      string foreignID = null,
      string originalMessage = null
    );
    long AllocateMaterialIDForCasting(string casting);
    MaterialDetails AllocateMaterialIDWithSerialAndWorkorder(
      string unique,
      string part,
      int numProc,
      string serial,
      string workorder,
      out IEnumerable<LogEntry> newLogEntries,
      DateTime? timeUTC = null
    );
    void SetDetailsForMaterialID(long matID, string unique, string part, int? numProc);

    /// <summary>
    /// Assign an existing raw casting to a job and record the historical action. Repeating the same
    /// job, part and process count changes nothing; contradictory assignment details are rejected.
    /// </summary>
    void AssignCastingToJob(long matID, string unique, string part, int numProc, DateTime timeUTC);
    void RecordPathForProcess(long matID, int process, int path);
    void CreateMaterialID(long matID, string unique, string part, int numProc);
    MaterialDetails GetMaterialDetails(long matID);
    IReadOnlyList<MaterialDetails> GetMaterialDetailsForSerial(string serial);
    List<MaterialDetails> GetMaterialForWorkorder(string workorder);
    long CountMaterialForWorkorder(string workorder, string part = null);
    List<MaterialDetails> GetMaterialForJobUnique(string jobUnique);
    long CountMaterialForJobUnique(string jobUnique);

    // --------------------------------------------------------------------------------
    // Queues
    // --------------------------------------------------------------------------------
    IReadOnlyList<long> AllocateCastingsInQueue(
      string queue,
      string casting,
      string unique,
      string part,
      int proc1Path,
      int numProcesses,
      int count
    );
    IReadOnlyList<long> AllocateCastingsInQueue(
      string queue,
      string casting,
      string unique,
      string part,
      int proc1Path,
      int numProcesses,
      int count,
      DateTime timeUTC
    );
    void MarkCastingsAsUnallocated(IEnumerable<long> matIds, string casting);
    bool IsMaterialInQueue(long matId);
    IEnumerable<QueuedMaterial> GetMaterialInQueueByUnique(string queue, string jobUnique);
    IEnumerable<QueuedMaterial> GetUnallocatedMaterialInQueue(
      string queue,
      string partNameOrCasting
    );
    IEnumerable<QueuedMaterial> GetMaterialInAllQueues();
    int? NextProcessForQueuedMaterial(long matId);
    BulkAddCastingResult BulkAddNewCastingsInQueue(
      string casting,
      int qty,
      string queue,
      IList<string> serials,
      string workorder,
      string operatorName,
      string reason = null,
      DateTime? timeUTC = null,
      bool throwOnExistingSerial = false
    );

    // --------------------------------------------------------------------------------
    // Inspections
    // --------------------------------------------------------------------------------
    List<InspectCount> LoadInspectCounts();
    void SetInspectCounts(IEnumerable<InspectCount> counts);
    IReadOnlyList<Decision> LookupInspectionDecisions(long matID);
    ImmutableDictionary<long, IReadOnlyList<Decision>> LookupInspectionDecisions(
      IEnumerable<long> matID
    );
    IEnumerable<LogEntry> MakeInspectionDecisions(
      long matID,
      int process,
      IEnumerable<PathInspection> inspections,
      DateTime? mutcNow = null
    );
    LogEntry StoreInspectionDecision(
      long matID,
      int proc,
      PathInspection insp,
      bool inspect,
      DateTime? utcNow = null
    );
    LogEntry ForceInspection(long matID, string inspType);
    LogEntry ForceInspection(long materialID, int process, string inspType, bool inspect);
    LogEntry ForceInspection(EventLogMaterial mat, string inspType, bool inspect);
    LogEntry ForceInspection(EventLogMaterial mat, string inspType, bool inspect, DateTime utcNow);
    void NextPieceInspection(PalletLocation palLoc, string inspType);
    void CheckMaterialForNextPeiceInspection(PalletLocation palLoc, long matID);

    // --------------------------------------------------------------------------------
    // Loading Jobs
    // --------------------------------------------------------------------------------
    HistoricJob LoadJob(string UniqueStr);
    ImmutableList<HistoricJob> LoadJobsBetween(string startingUniqueStr, string endingUniqueStr);
    bool DoesJobExist(string unique);
    ImmutableList<HistoricJob> LoadUnarchivedJobs();
    ImmutableList<HistoricJob> LoadJobsNotCopiedToSystem(
      DateTime startUTC,
      DateTime endUTC,
      bool includeDecremented = true
    );

    // Both history reads return complete schedules selected by job-route or station-use overlap.
    // Only fully stored downloads belong in alreadyKnownSchIds; this progress is independent of log counters.
    HistoricData LoadJobHistory(
      DateTime startUTC,
      DateTime endUTC,
      IEnumerable<string> alreadyKnownSchIds = null
    );
    RecentHistoricData LoadRecentJobHistory(
      DateTime startUTC,
      IEnumerable<string> alreadyKnownSchIds = null
    );
    MostRecentSchedule LoadMostRecentSchedule();
    IEnumerable<string> StationGroupsOnMostRecentSchedule();
    (
      ImmutableHashSet<string> rawMatQ,
      ImmutableHashSet<string> inProcQ
    ) QueuesOnMostRecentSchedule();
    ImmutableList<Workorder> WorkordersById(string workorderId);
    ImmutableDictionary<string, ImmutableList<Workorder>> WorkordersById(
      IReadOnlySet<string> workorderId
    );
    ImmutableList<Rebooking> LoadUnscheduledRebookings();

    // --------------------------------------------------------------------------------
    // Adding and Updating Jobs
    // --------------------------------------------------------------------------------
    // A schedule ID owns one immutable jobs/routes/simulation download; revised planning needs a new ID.
    /// <summary>Commit a download and return its accepted program revisions, resolved in the same transaction.</summary>
    NewJobs AddJobs(NewJobs newJobs, string expectedPreviousScheduleId, bool addAsCopiedToSystem);
    void AddPrograms(IEnumerable<NewProgramContent> programs, DateTime startingUtc);
    void UpdateCachedWorkorders(IEnumerable<Workorder> workorders);
    void ArchiveJob(string UniqueStr);
    void ArchiveJobs(
      IEnumerable<string> uniqueStrs,
      IEnumerable<NewDecrementQuantity> newDecrements = null,
      DateTime? nowUTC = null
    );
    void UnarchiveJob(string UniqueStr);
    void UnarchiveJobs(IEnumerable<string> uniqueStrs, DateTime? nowUTC = null);
    void MarkJobCopiedToSystem(string UniqueStr);
    void SetJobComment(string unique, string comment);
    void UpdateJobHold(string unique, HoldPattern newHold);
    void UpdateJobLoadUnloadHold(string unique, int proc, int path, HoldPattern newHold);
    void UpdateJobMachiningHold(string unique, int proc, int path, HoldPattern newHold);

    // --------------------------------------------------------------------------------
    // Decrements
    // --------------------------------------------------------------------------------
    void AddNewDecrement(
      IEnumerable<NewDecrementQuantity> counts,
      DateTime? nowUTC = null,
      IEnumerable<RemovedBooking> removedBookings = null
    );
    ImmutableList<DecrementQuantity> LoadDecrementsForJob(string unique);
    JobDecrementOperation LoadJobDecrementOperation(string operationId);

    // The caller serializes admission and supplies its authoritative commitments. This atomic
    // boundary records a completed result (including no-op), positive once-only cancellations,
    // and release of never-entered raw allocations. Replays return the original result.
    JobDecrementOperation RecordJobDecrementOperation(
      string operationId,
      ImmutableList<NewDecrementQuantity> counts,
      ImmutableList<RawMaterialToUnallocate> rawMaterial,
      DateTime nowUTC
    );
    List<JobAndDecrementQuantity> LoadDecrementQuantitiesAfter(long afterId);
    List<JobAndDecrementQuantity> LoadDecrementQuantitiesAfter(DateTime afterUTC);

    // --------------------------------------------------------------------------------
    // Programs
    // --------------------------------------------------------------------------------
    ProgramRevision LoadProgram(string program, long revision);
    ProgramRevision LoadMostRecentProgram(string program);
    string LoadProgramContent(string program, long revision);
    ImmutableList<ProgramRevision> LoadProgramRevisionsInDescendingOrderOfRevision(
      string program,
      int count,
      long? startRevision
    );
    List<ProgramRevision> LoadProgramsInCellController();
    ProgramRevision ProgramFromCellControllerProgram(string cellCtProgName);
    void SetCellControllerProgramForProgram(string program, long revision, string cellCtProgName);
  }

  public record InspectCount
  {
    public required string Counter { get; init; }
    public required int Value { get; init; }
    public required DateTime LastUTC { get; init; }
  }

  public record EventLogMaterial
  {
    public required long MaterialID { get; init; }
    public required int Process { get; init; }
    public required int Face { get; init; }

    public static EventLogMaterial FromLogMat(LogMaterial m)
    {
      return new EventLogMaterial()
      {
        MaterialID = m.MaterialID,
        Process = m.Process,
        Face = m.Face,
      };
    }
  }

  public sealed record BasketMaterial
  {
    public required long MaterialID { get; init; }
    public required int Process { get; init; }
  }

  public sealed record BasketSlotContents
  {
    public required ImmutableList<BasketMaterial> Material { get; init; }
    public ImmutableSortedDictionary<string, string> AdditionalData { get; init; } =
      ImmutableSortedDictionary<string, string>.Empty;
  }

  public sealed record BasketContents
  {
    public required int BasketId { get; init; }
    public required ImmutableSortedDictionary<int, BasketSlotContents> Slots { get; init; }
  }

  public sealed record BasketContentsChange
  {
    public required int BasketId { get; init; }

    /// <summary>Null means the basket must not yet have a current projection.</summary>
    [AllowNull]
    public required BasketContents Expected { get; init; }

    public required BasketContents Result { get; init; }
  }

  public sealed record BasketContentsOperation
  {
    public required ImmutableList<BasketContentsChange> Changes { get; init; }
  }

  public record Decision
  {
    public required long MaterialID { get; init; }
    public required string InspType { get; init; }
    public required string Counter { get; init; }
    public required bool Inspect { get; init; }
    public required bool Forced { get; init; }
    public required System.DateTime CreateUTC { get; init; }
  }

  public record PendingLoad
  {
    public required int Pallet { get; init; }
    public required string Key { get; init; }
    public required int LoadStation { get; init; }
    public required TimeSpan Elapsed { get; init; }
    public required TimeSpan ActiveOperationTime { get; init; }
    public required string ForeignID { get; init; }
  }

  public record MaterialToLoadOntoFace
  {
    public const string UnidentifiedMaterialKey = "UnidentifiedMaterial";

    public required ImmutableList<long> MaterialIDs { get; init; }
    public required int FaceNum { get; init; }
    public required int Process { get; init; }
    public required int? Path { get; init; }
    public required TimeSpan ActiveOperationTime { get; init; }

    /// <summary>
    /// Details for this specific LOAD event, persisted atomically as ProgramDetails. Callers are
    /// responsible for application-specific/namespaced keys and avoiding framework-reserved keys.
    /// These details belong to the event; they are not copied to later pallet cycles for carried material.
    /// </summary>
    public ImmutableDictionary<string, string> AdditionalData { get; init; } =
      ImmutableDictionary<string, string>.Empty;
    public string ForeignID { get; init; } = null;
    public string OriginalMessage { get; init; } = null;

    // Create tracking IDs and signal quarantine in the confirmed pallet load transaction.
    // Only RecordLoadUnloadComplete accepts this. MaterialIDs must be empty.
    public UnidentifiedPalletLoad UnidentifiedMaterial { get; init; }
  }

  public sealed record UnidentifiedPalletLoad
  {
    public required string JobUnique { get; init; }
    public required string PartName { get; init; }
    public required int NumProcesses { get; init; }
    public required int Quantity { get; init; }

    // These tracking IDs have no serial, so quarantine must be local.
    public required string QuarantineQueue { get; init; }
  }

  public record UnloadDestination
  {
    public string Queue { get; init; }
  }

  /// <summary>
  /// Basket-side manufacturing events for material transferred during a pallet load/unload. Timing is recorded
  /// on the corresponding pallet event.
  /// </summary>
  public abstract record PalletBasketTransfer
  {
    private PalletBasketTransfer() { }

    public required int BasketId { get; init; }
    public required ImmutableList<EventLogMaterial> Material { get; init; }

    public sealed record LoadOntoBasket : PalletBasketTransfer;

    public sealed record UnloadFromBasket : PalletBasketTransfer;
  }

  public abstract record BasketCycleBoundary
  {
    private BasketCycleBoundary() { }

    public required int BasketId { get; init; }

    /// <summary>
    /// Slot-aware material associated with the boundary. An end declares the complete material
    /// carried during the ending cycle. A start declares the complete basket contents at the
    /// boundary; later basket loads may add material before that cycle ends.
    /// </summary>
    public required ImmutableList<EventLogMaterial> Material { get; init; }

    public sealed record End : BasketCycleBoundary;

    public sealed record Start : BasketCycleBoundary;
  }

  public sealed record PalletBasketLoadUnloadCompletion
  {
    public required ImmutableList<PalletBasketTransfer> Transfers { get; init; }
    public required ImmutableList<BasketCycleBoundary> CycleBoundaries { get; init; }
    public ImmutableList<BasketContentsChange> ContentsChanges { get; init; } = [];
  }

  public abstract record BasketStationTransfer
  {
    private BasketStationTransfer() { }

    public required int BasketId { get; init; }
    public required ImmutableList<EventLogMaterial> Material { get; init; }

    /// <summary>
    /// Expected accounting time for this entire transfer, including every material in
    /// <see cref="Material"/>.
    /// </summary>
    public required TimeSpan ActiveOperationTime { get; init; }

    public sealed record LoadOntoBasket : BasketStationTransfer;

    public sealed record UnloadFromBasket : BasketStationTransfer
    {
      /// <summary>
      /// The local or configured external destination queue, or null when the material is
      /// transferred directly without entering a queue.
      /// </summary>
      public string DestinationQueue { get; init; }
    }
  }

  public sealed record BasketStationOperation
  {
    public required ImmutableList<BasketStationTransfer> Transfers { get; init; }
    public required ImmutableList<BasketCycleBoundary> CycleBoundaries { get; init; }
    public ImmutableList<BasketContentsChange> ContentsChanges { get; init; } = [];
  }

  public record MaterialToUnloadFromFace
  {
    public const string UnaccountedQuantityKey = "UnaccountedQuantity";
    public const string UnaccountedFaceKey = "UnaccountedFace";

    public required ImmutableDictionary<
      long,
      UnloadDestination
    > MaterialIDToDestination { get; init; }
    public ImmutableDictionary<string, string> AdditionalData { get; init; } =
      ImmutableDictionary<string, string>.Empty;
    public required int FaceNum { get; init; }
    public required int Process { get; init; }
    public required TimeSpan ActiveOperationTime { get; init; }

    // For a completed physical unload with unknown identities. The destination map must be empty.
    public int? UnaccountedQuantity { get; init; }
    public string ForeignID { get; init; } = null;
    public string OriginalMessage { get; init; } = null;
  }

  public record QueuedMaterial
  {
    public required long MaterialID { get; init; }
    public required string Queue { get; init; }
    public required int Position { get; init; }
    public required string Unique { get; init; }
    public required string PartNameOrCasting { get; init; }
    public required int NumProcesses { get; init; }
    public string Serial { get; init; }
    public string Workorder { get; init; }
    public required ImmutableDictionary<int, int> Paths { get; init; } // key is process, value is path
    public DateTime? AddTimeUTC { get; init; }
    public int? NextProcess { get; init; }
  }

  public record NewDecrementQuantity
  {
    public required string JobUnique { get; init; }
    public required string Part { get; init; }
    public required int Quantity { get; init; }
  }

  public record RemovedBooking
  {
    public required string JobUnique { get; init; }
    public required string BookingId { get; init; }
  }

  public record BulkAddCastingResult
  {
    public required HashSet<long> MaterialIds { get; init; }
    public required IReadOnlyList<LogEntry> Logs { get; init; }
  }
}
