/* Copyright (c) 2023, John Lenz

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
using System.Collections.Immutable;

namespace BlackMaple.MachineFramework
{
  /// <summary>Limits for material identifiers exposed through the JSON API.</summary>
  public static class MaterialId
  {
    /// <summary>The largest integer represented exactly by JavaScript JSON clients.</summary>
    public const long MaxValue = 9_007_199_254_740_991;
  }

  ///Stores what is currently happening to a piece of material.
  public record InProcessMaterialAction
  {
    // This should be a sum type, and while C# sum types can work with some helper code it doesn't work
    // well for serialization.

    public enum ActionType
    {
      Waiting = 0,
      Loading,
      UnloadToInProcess, // unload, but keep the material around because more processes must be machined
      UnloadToCompletedMaterial, // unload and the material has been completed
      Machining,
      LoadingToBasket,
    }

    public required ActionType Type { get; init; }

    /// <summary>
    /// The backend declares that automation controls this transfer. Defaults to false for human
    /// loading/unloading. A declaring backend must retain quarantine signals through completion,
    /// delayed manufacturing events and restart, until disposition and fresh readmission.
    /// </summary>
    public bool AutomatedTransfer { get; init; }

    /// <summary>
    /// An opaque identifier shared by material actions in one station work phase, including
    /// anonymous raw material. Completion uses BasketLoadStationWork.WorkId.
    /// </summary>
    public string? WorkId { get; init; }

    /// <summary>
    /// Opaque operation-instance token identifying the currently offered cancellation of one
    /// complete operator-facing load-station instruction. The instruction may include loading,
    /// unloading, basket transfers, or unload/reload operations. Every material in one atomic
    /// cancellation unit carries the same nonblank token; it remains stable while the advertised
    /// operation is unchanged and changes when the operation's membership or cancellation effects
    /// change. It is not a reusable slot or operation-category identifier.
    /// </summary>
    public string? LoadCancellationId { get; init; }

    // If Type = Loading
    public int? LoadOntoPalletNum { get; init; }

    public int? LoadOntoFace { get; init; }

    public int? ProcessAfterLoad { get; init; }

    public int? PathAfterLoad { get; init; }

    public int? LoadFromBasketId { get; init; }

    // If Type = LoadingToBasket
    public int? LoadToBasketId { get; init; }

    /// <summary>The one-based destination slot within <see cref="LoadToBasketId"/>.</summary>
    public int? LoadToBasketSlot { get; init; }

    //If Type = UnloadToInProcess
    public string? UnloadIntoQueue { get; init; }

    public int? UnloadToBasketId { get; init; }

    /// <summary>The one-based destination slot within <see cref="UnloadToBasketId"/>.</summary>
    public int? UnloadToBasketSlot { get; init; }

    //If Type = Loading, LoadingToBasket, UnloadToInProcess, or UnloadToCompletedMaterial
    public TimeSpan? ElapsedLoadUnloadTime { get; init; }

    // If Type = Machining
    public string? Program { get; init; }

    public TimeSpan? ElapsedMachiningTime { get; init; }

    public TimeSpan? ExpectedRemainingMachiningTime { get; init; }
  }

  ///Stores the current location of a piece of material.  If a transfer operation is currently in process
  ///(such as unloading), the location will store the previous location and the action will store the new location.
  public record InProcessMaterialLocation
  {
    //Again, this should be a sum type.
    public enum LocType
    {
      Free = 0, // No cell-tracked location; this does not establish operator ownership.
      OnPallet,
      InQueue,
      InBasket,
    }

    public required LocType Type { get; init; }

    //If Type == OnPallet
    public int? PalletNum { get; init; }

    public int? Face { get; init; }

    //If Type == InQueue
    public string? CurrentQueue { get; init; }

    //If Type == InQueue or Type == Free
    public int? QueuePosition { get; init; }

    //If Type == InBasket
    public int? BasketId { get; init; }

    /// <summary>The one-based physical slot within <see cref="BasketId"/>.</summary>
    public int? BasketSlot { get; init; }
  }

  //Stores information about a piece of material, where it is, and what is happening to it.
  public record InProcessMaterial
  {
    // Information about the material
    public required long MaterialID { get; init; }

    public required string JobUnique { get; init; }

    public required string PartName { get; init; }

    public required int Process { get; init; } // When in a queue, the process is the last completed process

    public required int Path { get; init; }

    public string? Serial { get; init; }

    public string? WorkorderId { get; init; }

    public required ImmutableList<string> SignaledInspections { get; init; }

    public bool? QuarantineAfterUnload { get; init; }

    public string? Problem { get; init; }

    // 0-based index into the JobPlan.MachiningStops array for the last completed stop.  Null or negative values
    // indicate no machining stops have yet completed.
    public int? LastCompletedMachiningRouteStopIndex { get; init; }

    // Where is the material?
    public required InProcessMaterialLocation Location { get; init; }

    // What is currently happening to the material?
    public required InProcessMaterialAction Action { get; init; }
  }

  public record MaterialDetails
  {
    public required long MaterialID { get; init; }

    public string? JobUnique { get; init; }

    public required string PartName { get; init; }

    public int NumProcesses { get; init; }

    public string? Workorder { get; init; }

    public string? Serial { get; init; }

    /// <summary>Whether this material ID was allocated for a load with unknown identity.</summary>
    public bool Unidentified { get; init; }

    public ImmutableDictionary<int, int>? Paths { get; init; } // key is process, value is path
  }

  /// <summary>Material details used by an idempotent batch allocation.</summary>
  public sealed record MaterialToAllocate
  {
    public required string JobUnique { get; init; }

    public required string PartName { get; init; }

    public required int NumProcesses { get; init; }

    public required ImmutableDictionary<int, int> Paths { get; init; }
  }

  public record PossibleJobAndProcess
  {
    public required string JobUnique { get; init; }

    public required int LastCompletedProcess { get; init; }
    public string? Workorder { get; init; }
  }

  public record ScannedPotentialNewMaterial
  {
    // If selected by the user, call IJobAndQueueControl.AddUnallocatedCastingToQueue with the casting
    // Key is queue, value is the casting name
    public ImmutableDictionary<
      string,
      ImmutableSortedSet<string>
    >? PossibleCastingsByQueue { get; init; }

    // If selected by the user, call IJobAndQueueControl.AddUnprocessedMaterialToQueue
    // Key is the queue, value is the job and last completed process
    public ImmutableDictionary<
      string,
      ImmutableList<PossibleJobAndProcess>
    >? PossibleJobsByQueue { get; init; }

    public string? Workorder { get; init; }

    public string? Serial { get; init; }
  }

  public record ScannedMaterial
  {
    public MaterialDetails? ExistingMaterial { get; init; }

    public ScannedPotentialNewMaterial? PotentialNewMaterial { get; init; }
  }
}
