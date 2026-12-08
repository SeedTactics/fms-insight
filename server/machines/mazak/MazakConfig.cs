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

#nullable enable

using System;
using System.Collections.Immutable;
using System.Linq;
using BlackMaple.MachineFramework;
using Microsoft.Extensions.Configuration;

namespace MazakMachineInterface
{
  // One normalized transfer. Face identifies a subposition on the pallet. Process is the
  // FMS manufacturing process and Path is currently 1.
  public sealed record MazakLoadUnloadFace
  {
    public required string ForeignId { get; init; }
    public required string PartName { get; init; }
    public required string JobUnique { get; init; }
    public required int Process { get; init; }
    public required int Path { get; init; }
    public required int Face { get; init; }

    // Process number from the controller record. Split schedules report native process 1.
    public int? NativeProcess { get; init; }
    public required int Quantity { get; init; }
  }

  public sealed record MazakLoadUnloadContext
  {
    public required int Pallet { get; init; }
    public required int LoadStation { get; init; }
    public required DateTime TimeUTC { get; init; }
    public required ImmutableList<MazakLoadUnloadFace> Loads { get; init; }
    public required ImmutableList<MazakLoadUnloadFace> Unloads { get; init; }
    public required ImmutableList<BlackMaple.MachineFramework.LogEntry> CurrentPalletLog { get; init; }

    // Pallet subpositions whose current material identities cannot be established.
    public ImmutableHashSet<int> UnaccountedPalletFaces { get; init; } = [];
  }

  // Exact material and optional details belong to one source LOAD event.
  public sealed record MazakResolvedLoad
  {
    public required ImmutableList<long> MaterialIds { get; init; }

    // If true, Insight allocates new material IDs and marks them for quarantine;
    // MaterialIds must be empty. If false, MaterialIds must identify all loaded pieces.
    // Return UnableToResolve if neither is possible.
    public bool TrackUnidentifiedMaterial { get; init; }

    // LOAD ProgramDetails: callers own key namespacing and must avoid framework-reserved keys.
    public ImmutableDictionary<string, string> AdditionalData { get; init; } =
      ImmutableDictionary<string, string>.Empty;
  }

  public sealed record MazakResolvedUnload
  {
    // An exact resolver supplies quarantine routing, including through intermediate baskets.
    public required ImmutableDictionary<
      long,
      UnloadDestination?
    > MaterialIDToDestination { get; init; }

    // If true, record the unload without material IDs or production credit;
    // MaterialIDToDestination must be empty. The same visit must establish a
    // verified replacement load on the previously unaccounted face.
    // If false, supply the identities and destinations of all unloaded pieces.
    public bool MaterialUnaccounted { get; init; }

    // UNLOAD ProgramDetails: callers own key namespacing and must avoid framework-reserved keys.
    public ImmutableDictionary<string, string> AdditionalData { get; init; } =
      ImmutableDictionary<string, string>.Empty;
  }

  public abstract record MazakLoadUnloadResolution
  {
    private MazakLoadUnloadResolution() { }

    public sealed record NotApplicable : MazakLoadUnloadResolution;

    // Each dictionary must cover exactly the corresponding context's ForeignIds. The translator
    // owns face/process/path, timestamps, foreign IDs and timing. A null unload destination means
    // ordinary unload without a queue. Explicit basket transfers identify basket destinations.
    public sealed record Resolved : MazakLoadUnloadResolution
    {
      public required ImmutableDictionary<string, MazakResolvedLoad> MaterialForLoads { get; init; }
      public required ImmutableDictionary<
        string,
        MazakResolvedUnload
      > MaterialForUnloads { get; init; }
      public PalletBasketLoadUnloadCompletion? BasketCompletion { get; init; }
    }

    // Exact details were expected but unavailable. The station policy determines whether ordinary
    // material selection is allowed.
    public sealed record UnableToResolve(string Reason) : MazakLoadUnloadResolution;
  }

  public record MazakConfig
  {
    public required MazakDbType DBType { get; init; }
    public string? SQLConnectionString { get; init; }
    public string? OleDbDatabasePath { get; init; }
    public string? LogCSVPath { get; init; }
    public string? ProgramDirectory { get; init; }
    public string? LoadCSVPath { get; init; }

    /// <summary>
    /// A stable, unique controller identity when sharing a repository. Leave the original
    /// controller's source unset to preserve its existing CSV foreign IDs.
    /// </summary>
    public string? CsvLogSource { get; init; }

    internal string CsvLogForeignIDPrefix =>
      string.IsNullOrEmpty(CsvLogSource) ? "" : $"Mazak:{Uri.EscapeDataString(CsvLogSource)}:";

    /// <summary>Returns the repository key for a raw controller CSV filename.</summary>
    public string CsvLogForeignID(string filename) => CsvLogForeignIDPrefix + filename;

    public Uri? ProxyDBUri { get; init; }
    public bool UseStartingOffsetForDueDate { get; init; } = true;
    public bool WaitForAllCastings { get; init; } = false;
    public bool SynchronizeRawMaterialInQueues { get; init; } = true;

    public ImmutableList<int>? MachineNumbers { get; init; } = null;
    public int StartingPalletNumber { get; init; } = 1;

    // List position is the one-based controller station; values are Insight job/log station IDs.
    // Null preserves identity numbering. Explicit maps must cover every controller station used.
    private ImmutableList<int>? _loadStationNumbers;
    public ImmutableList<int>? LoadStationNumbers
    {
      get => _loadStationNumbers;
      init
      {
        if (
          value != null
          && (
            value.Count == 0
            || value.Count > 10
            || value.Any(n => n <= 0)
            || value.Distinct().Count() != value.Count
          )
        )
          throw new ArgumentException(
            "Load station numbers must contain 1–10 unique positive station IDs."
          );
        _loadStationNumbers = value;
      }
    }

    // When a robot is configured in the Mazak software, it can jump ahead when searching
    // for the next part to load, which can cause parts to run out of sequence (because
    // the fixture group is used first to determine what to do next, then schedule due date,
    // then priority).  Setting all groups to zero is dangerous because it could place everything
    // simulatiously on the pallet, but at least the current version of Mazak won't place things
    // simulatiously on the pallet if the schedules have different due dates and priorities.
    // This hack of setting everything to zero is the only workaround on the current mazak version,
    // although that could change on any future versions.  Thus this must be manually configured
    // in a plugin after testing with the specific Mazak cell controller version in use.
    public bool OverrideFixtureGroupToZero { get; init; } = false;

    public Func<IRepository, CurrentStatus, CurrentStatus>? AdjustCurrentStatus { get; init; }

    // Backend-only policy, derived from the job's route/configuration; not an allocator option.
    // Selected jobs use repository production accounting instead of controller quantities.
    // Their backend owns supply admission, cancellation, schedule retirement and job archival.
    // Generic queue reconciliation and automatic schedule deletion/archival leave them alone;
    // the generic decrement command refuses mixed ownership before changing any jobs.
    // Null preserves controller-owned quantities for every job. Keep this predicate pure and
    // stable throughout a job's lifetime. AdjustCurrentStatus can add external reservations.
    public Func<Job, bool>? UseInsightJobQuantities { get; init; }

    public bool UsesInsightJobQuantities(Job? job) =>
      job != null && UseInsightJobQuantities?.Invoke(job) == true;

    public Func<ToolPocketRow, string>? ExtractToolName { get; init; }
    public ConvertJobsToMazakParts.ProcessFromJobDelegate? ProcessFromJob { get; init; }

    // Invoked once for a complete L/U chunk, before ordinary material selection can write anything.
    // The callback must only read the repository and supply a resolution; it must not write FMS or
    // close external occurrences. The translator commits; external reconciliation can observe it.
    // Missing, invalid, or unsuccessful resolutions use ordinary translation where the station
    // and route allow it. Later split loads without an input queue require resolution.
    // Visits that cannot be accounted for are recorded as discrepancies and ingestion continues.
    // Convert failures reading the integration's own evidence store to UnableToResolve.
    public Func<
      IRepository,
      MazakLoadUnloadContext,
      MazakLoadUnloadResolution
    >? ResolveLoadUnloadTransaction { get; init; }

    // Insight load station numbers where the resolver must account for every transfer,
    // such as robot stations where ordinary material selection could pick the wrong pieces.
    // A failed resolution records a discrepancy instead of falling back to ordinary
    // material selection. Later controller events continue to be processed.
    public ImmutableHashSet<int> ExactLoadUnloadStations { get; init; } = [];

    // Optional quiet periods keyed by Insight load station number. Allow a trailing
    // load/unload group to be processed without waiting for another controller event.
    // Choose an interval long enough for all CSVs from a visit to become visible.
    // Stations not configured here retain the default behavior of waiting for a later event.
    public ImmutableDictionary<int, TimeSpan> TrailingLoadUnloadQuietPeriods { get; init; } =
      ImmutableDictionary<int, TimeSpan>.Empty;

    // Optional integration guard while material handling still owns this pallet's outcome.
    // Receives the mapped Insight pallet number; null preserves normal reconciliation.
    // Must be a fast, deterministic, local/read-only predicate. Do not perform remote
    // equipment I/O here: this runs inside ordinary event processing/reconciliation.
    public Func<int, bool>? CanQuarantineMissingMaterial { get; init; }

    // Convert Mazak-internal pallet number (1, 2, 3...) to FMS Insight pallet number
    public int TranslatePalletNumber(int mazakPallet) => mazakPallet - 1 + StartingPalletNumber;

    // Convert FMS Insight pallet number back to Mazak-internal number
    public int InversePalletNumber(int fmsPallet) => fmsPallet - StartingPalletNumber + 1;

    // Convert Mazak-internal load station number to FMS Insight load station number
    public int TranslateLoadStationNumber(int mazakLul) =>
      LoadStationNumbers == null ? mazakLul
      : mazakLul > 0 && mazakLul <= LoadStationNumbers.Count ? LoadStationNumbers[mazakLul - 1]
      : throw new ArgumentOutOfRangeException(
        nameof(mazakLul),
        "Unmapped controller load station."
      );

    // Convert FMS Insight load station number back to Mazak-internal number
    public int InverseLoadStationNumber(int fmsLul)
    {
      var local = LoadStationNumbers == null ? fmsLul : LoadStationNumbers.IndexOf(fmsLul) + 1;
      return local > 0 && local <= 10
        ? local
        : throw new ArgumentOutOfRangeException(nameof(fmsLul), "Unmapped Insight load station.");
    }

    public static MazakConfig Load(IConfiguration configuration)
    {
      var cfg = configuration.GetSection("Mazak");
      var loadStationNumbers = cfg["Load Station Numbers"] is string configuredStations
        ? configuredStations.Split(',').Select(s => int.Parse(s.Trim())).ToImmutableList()
        : null;
      var localDbPath = cfg.GetValue<string>("Database Path") ?? "c:\\Mazak\\NFMS\\DB";
      var proxyDBUrl = cfg.GetValue<string?>("Proxy DB Url");
      var dbtype = DetectMazakType(cfg, localDbPath, proxyDBUrl);

      // database settings
      string dbConnStr;
      var sqlConnectString = cfg.GetValue<string>("SQL ConnectionString");
      if (!string.IsNullOrEmpty(sqlConnectString))
      {
        dbConnStr = sqlConnectString;
      }
      else if (dbtype == MazakDbType.MazakSmooth)
      {
        var b = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
        {
          UserID = "mazakpmc",
          Password = "Fms-978",
          DataSource = "(local)",
          TrustServerCertificate = true,
        };
        dbConnStr = b.ConnectionString;
      }
      else
      {
        dbConnStr =
          "Provider=Microsoft.ACE.OLEDB.12.0;Password=\"\";User ID=Admin;Mode=Share Deny None;";
      }

      // log csv
      var logPath = cfg.GetValue<string>("Log CSV Path") ?? "c:\\Mazak\\FMS\\Log";
      if (
        string.IsNullOrEmpty(proxyDBUrl)
        && (dbtype == MazakDbType.MazakSmooth || dbtype == MazakDbType.MazakWeb)
        && !System.IO.Directory.Exists(logPath)
      )
      {
        Serilog.Log.Error(
          "Log CSV Directory {path} does not exist.  Set the directory in the config.ini file.",
          logPath
        );
      }

      string? loadPath = null;
      if (string.IsNullOrEmpty(proxyDBUrl) && dbtype == MazakDbType.MazakWeb)
      {
        loadPath = cfg.GetValue<string>("Load CSV Path") ?? "c:\\mazak\\FMS\\LDS";
        if (!System.IO.Directory.Exists(loadPath))
        {
          Serilog.Log.Error(
            "Load CSV Directory {path} does not exist.  Set the directory in the config.ini file.",
            loadPath
          );
        }
      }

      Uri? proxyUri = null;
      if (!string.IsNullOrEmpty(proxyDBUrl))
      {
        var b = new UriBuilder(proxyDBUrl);
        if (b.Port == 80 && !proxyDBUrl.Contains(":80"))
        {
          b.Port = 5200;
        }
        proxyUri = b.Uri;
      }

      var machNumsCfg = cfg.GetValue<string>("Machine Numbers");
      var machineNumbers = ImmutableList.CreateBuilder<int>();
      if (!string.IsNullOrEmpty(machNumsCfg))
      {
        foreach (var nstr in machNumsCfg.Split(','))
        {
          if (int.TryParse(nstr.Trim(), out var n))
          {
            machineNumbers.Add(n);
          }
          else
          {
            Serilog.Log.Error("Invalid machine number {num}", nstr.Trim());
          }
        }
      }

      return new MazakConfig
      {
        DBType = dbtype,
        SQLConnectionString = dbConnStr,
        OleDbDatabasePath = localDbPath,
        ProxyDBUri = proxyUri,
        LogCSVPath = logPath,
        LoadCSVPath = loadPath,
        MachineNumbers = machineNumbers.Count > 0 ? machineNumbers.ToImmutable() : null,
        ProgramDirectory = cfg.GetValue<string?>("Program Directory") ?? "C:\\NCProgs",
        UseStartingOffsetForDueDate = Convert.ToBoolean(
          cfg.GetValue("Use Starting Offset For Due Date", "true")
        ),
        WaitForAllCastings = cfg.GetValue<bool>("Wait For All Castings", false),
        StartingPalletNumber = cfg.GetValue<int>("Starting Pallet Number", 1),
        LoadStationNumbers = loadStationNumbers,
      };
    }

    private static MazakDbType DetectMazakType(
      IConfigurationSection cfg,
      string localDbPath,
      string? proxyUrl
    )
    {
      var webver = cfg.GetValue<bool>("Web Version");
      var smoothVer = cfg.GetValue<bool>("Smooth Version");

      string testPath = System.IO.Path.Combine(localDbPath, "FCREADDAT01.mdb");

      if (webver)
      {
        if (!System.IO.File.Exists(testPath) && string.IsNullOrEmpty(proxyUrl))
        {
          Serilog.Log.Error(
            "Mazak Web Version selected, but database file {path} does not exist.",
            testPath
          );
        }
      }

      if (webver)
        return MazakDbType.MazakWeb;
      else if (smoothVer)
        return MazakDbType.MazakSmooth;

      if (System.IO.File.Exists(testPath))
      {
        Serilog.Log.Information(
          "Assuming Mazak WEB version.  If this is incorrect it can be changed in the settings."
        );
        return MazakDbType.MazakWeb;
      }
      else
      {
        Serilog.Log.Information(
          "Assuming Mazak Smooth version.  If this is incorrect it can be changed in the settings."
        );
        return MazakDbType.MazakSmooth;
      }
    }
  }
}
