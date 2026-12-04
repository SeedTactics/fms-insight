#nullable enable
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlackMaple.MachineFramework;
using RepositoryLogEntry = BlackMaple.MachineFramework.LogEntry;

namespace MazakMachineInterface;

/// <summary>A completed controller visit whose transfers could not be recorded safely.</summary>
public sealed record MazakUnaccountedVisit
{
  private const string Program = "MazakUnaccountedVisit";

  public required string Controller { get; init; }
  public required int LoadStation { get; init; }
  public required int Pallet { get; init; }

  // The controller events retain their qualified repository foreign IDs.
  public required ImmutableList<LogEntry> Transfers { get; init; }
  public required string Reason { get; init; }

  // A delayed audit write retains the cutoff from when the original visit was processed.
  [JsonInclude]
  internal long? PreviousPalletCounter { get; init; }

  internal RepositoryLogEntry Record(IRepository repository) =>
    repository.RecordGeneralMessage(
      mats: [],
      program: Program,
      result: Program,
      pallet: Pallet,
      timeUTC: Transfers[0].TimeUTC,
      foreignId: Transfers[^1].ForeignID,
      extraData: new Dictionary<string, string> { [Program] = JsonSerializer.Serialize(this) }
    );

  internal static ImmutableList<RepositoryLogEntry> RecordedEntries(
    IRepository repository,
    int pallet
  ) => repository.GetPalletLogEntries(pallet, LogType.GeneralMessage, Program);

  public static IEnumerable<MazakUnaccountedVisit> ReadForPallet(
    IRepository repository,
    int pallet
  ) => RecordedEntries(repository, pallet).Select(Read).OfType<MazakUnaccountedVisit>();

  public static MazakUnaccountedVisit? Read(RepositoryLogEntry entry)
  {
    if (
      entry is not { LogType: LogType.GeneralMessage, Program: Program }
      || entry.ProgramDetails?.GetValueOrDefault(Program) is not { } json
    )
      return null;
    try
    {
      return JsonSerializer.Deserialize<MazakUnaccountedVisit>(json);
    }
    catch (JsonException)
    {
      return null;
    }
  }

  internal CurrentStatusAlarm Alarm() =>
    new()
    {
      Code = "mazak-unaccounted-visit",
      Message =
        $"{Controller} could not account for load station {LoadStation}, pallet {Pallet}, CSV {string.Join(", ", Transfers.Select(e => e.ForeignID))}. {Reason}",
      Impact = AlarmImpact.Informational,
    };
}

internal sealed record PendingMazakVisit(MazakUnaccountedVisit Visit, bool AwaitingReceipt)
{
  internal long Cutoff => Visit.PreviousPalletCounter ?? long.MaxValue;

  internal static bool IsCompletedTransfer(
    RepositoryLogEntry? receipt,
    LogEntry source,
    int pallet,
    int station
  ) =>
    receipt is { LogType: LogType.LoadUnloadCycle, StartOfCycle: false }
    && receipt.Pallet == pallet
    && receipt.LocationNum == station
    && receipt.ForeignID == source.ForeignID
    && receipt.Result == (source.Code == LogCode.LoadEnd ? "LOAD" : "UNLOAD");
}
