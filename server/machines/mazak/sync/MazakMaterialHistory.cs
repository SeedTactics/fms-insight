using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using BlackMaple.MachineFramework;
using RepositoryLogEntry = BlackMaple.MachineFramework.LogEntry;

namespace MazakMachineInterface;

public static class MazakMaterialHistory
{
  // Persisted event marker: keep its value compatible with existing removal history.
  public const string MissingMaterialReason = "MaterialMissingOnPallet";

  internal static bool IncludesFace(ImmutableHashSet<int> faces, int face) =>
    faces.Contains(0) || faces.Contains(face);

  private static IEnumerable<(long Counter, MazakUnaccountedVisit Visit)> UnaccountedVisits(
    IEnumerable<RepositoryLogEntry> history
  ) =>
    history
      .Select(entry => (entry.Counter, Visit: MazakUnaccountedVisit.Read(entry)))
      .Where(pair => pair.Visit is not null)
      .Select(pair => (pair.Counter, pair.Visit!));

  // Keep the original manufacturing history. A discrepancy ends any previous assignment
  // on its faces for purposes of tracking material still on the pallet.
  public static IReadOnlyList<RepositoryLogEntry> WithoutStalePalletMaterial(
    IReadOnlyList<RepositoryLogEntry> history
  )
  {
    var visits = UnaccountedVisits(history).ToImmutableList();
    if (visits.IsEmpty)
      return history;
    var cutoffs = FaceCutoffs(visits);
    var legacyCutoffs = FaceCutoffs(visits.Where(p => p.Visit.AffectedFaces is null));
    var palletCutoff = cutoffs.GetValueOrDefault(0, -1);

    // Older split-schedule machining records could use the job process as the face.
    // Keep the identity-based cutoff for discrepancies recorded under that convention.
    var legacyMaterialCutoffs = legacyCutoffs.IsEmpty
      ? ImmutableDictionary<long, long>.Empty
      : history
        .SelectMany(entry =>
          entry
            .Material.Select(m =>
              (m.MaterialID, Cutoff: legacyCutoffs.GetValueOrDefault(m.Face, -1))
            )
            .Where(m => m.Cutoff >= entry.Counter)
        )
        .GroupBy(m => m.MaterialID)
        .ToImmutableDictionary(group => group.Key, group => group.Max(m => m.Cutoff));
    return history
      .Select(entry =>
        entry with
        {
          Material = entry
            .Material.Where(m =>
              palletCutoff < entry.Counter
              && cutoffs.GetValueOrDefault(m.Face, -1) < entry.Counter
              && legacyMaterialCutoffs.GetValueOrDefault(m.MaterialID, -1) < entry.Counter
            )
            .ToImmutableList(),
        }
      )
      .ToImmutableList();
  }

  private static ImmutableDictionary<int, long> FaceCutoffs(
    IEnumerable<(long Counter, MazakUnaccountedVisit Visit)> visits
  ) =>
    visits
      .SelectMany(pair => pair.Visit.PalletFaces().Select(face => (Face: face, pair.Counter)))
      .GroupBy(pair => pair.Face)
      .ToImmutableDictionary(group => group.Key, group => group.Max(x => x.Counter));

  internal static ImmutableDictionary<int, MazakUnaccountedVisit> UnaccountedFaces(
    IRepository repository,
    int pallet,
    IEnumerable<int> faces
  )
  {
    var discrepancies = MazakUnaccountedVisit.RecordedEntries(repository, pallet);
    if (discrepancies.IsEmpty)
      return ImmutableDictionary<int, MazakUnaccountedVisit>.Empty;
    // Zero marks the whole pallet. Expand that discrepancy to observed physical faces.
    var observedFaces = faces.Where(face => face > 0).ToImmutableHashSet();
    // Transfers on another face can start a new pallet cycle. This lookup spans those
    // boundaries and clears each face only after a later load was recorded there.
    return UnaccountedVisits(discrepancies)
      .SelectMany(pair =>
        pair.Visit.PalletFaces()
          .SelectMany(affected =>
            (affected > 0 ? Enumerable.Repeat(affected, 1) : observedFaces).Select(face =>
              (Face: face, pair.Counter, pair.Visit)
            )
          )
      )
      .GroupBy(face => face.Face)
      .Select(group => group.MaxBy(face => face.Counter))
      .Where(face => !repository.PalletFaceLoadedAfter(pallet, face.Face, face.Counter))
      .ToImmutableDictionary(face => face.Face, face => face.Visit);
  }

  // A read-local snapshot, not a cache across translations or repository writes. Batch the
  // histories once rather than loading/deserializing a material's full log for every old event.
  public static ImmutableDictionary<long, long> LoadRemovalCounters(
    IRepository repository,
    IEnumerable<long> materialIds
  )
  {
    var ids = materialIds.Where(id => id >= 0).ToImmutableHashSet();
    if (ids.IsEmpty)
      return ImmutableDictionary<long, long>.Empty;
    return repository
      .GetLogForMaterial(ids, includeInvalidatedCycles: true)
      .Where(e => e.LogType == LogType.AddToQueue && e.Program == MissingMaterialReason)
      .SelectMany(e =>
        e.Material.Where(m => ids.Contains(m.MaterialID)).Select(m => (m.MaterialID, e.Counter))
      )
      .GroupBy(m => m.MaterialID)
      .ToImmutableDictionary(g => g.Key, g => g.Max(m => m.Counter));
  }

  // Removal remains a placement fact when queue progress is invalidated. A later actual
  // LOAD has a newer counter and establishes a new assignment normally.
  public static bool WasRemovedAfter(
    IReadOnlyDictionary<long, long> removalCounters,
    long material,
    long counter
  ) => removalCounters.TryGetValue(material, out var removedAt) && removedAt > counter;
}
