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
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data;
using System.Linq;
using BlackMaple.MachineFramework;
using MazakMachineInterface;
using NSubstitute;
using Shouldly;

namespace BlackMaple.FMSInsight.Mazak.Tests
{
  public class BuildMazakPartsSpec
  {
    private readonly MazakConfig defaultMazakCfg = new()
    {
      SQLConnectionString = "unused",
      LogCSVPath = "unused path",
      ProgramDirectory = "unused prog dir",
      DBType = MazakDbType.MazakWeb,
    };

    [Test]
    [Arguments(MazakDbType.MazakSmooth, "2", "1")]
    [Arguments(MazakDbType.MazakSmooth, "512", "1", 10)]
    public async System.Threading.Tasks.Task ExplicitLoadStationMapWritesControllerCoordinates(
      MazakDbType type,
      string loadMask,
      string unloadMask,
      int localLoad = 2
    )
    {
      var map =
        localLoad == 10
          ? Enumerable.Range(101, 10).ToImmutableList()
          : ImmutableList.Create(10, 30);
      var job = CreateBasicStopsWithProg("mapped", "mapped-part", 1, new[] { new[] { 4 } });
      job = job with
      {
        Processes = job
          .Processes.Select(p =>
            p with
            {
              Paths = p
                .Paths.Select(path => path with { Load = [map[localLoad - 1]], Unload = [map[0]] })
                .ToImmutableList(),
            }
          )
          .ToImmutableList(),
      };
      var part = new MazakPart(job, 1, 1);
      var writer = new MazakProcessFromJob(
        part,
        1,
        1,
        new ProgramRevision
        {
          ProgramName = "program",
          Revision = 1,
          CellControllerProgramName = "1001",
        }
      );
      var config = defaultMazakCfg with { DBType = type, LoadStationNumbers = map };
      var row = new MazakPartRow { PartName = part.PartName };
      writer.CreateDatabaseRow(row, "fixture", config);
      await Assert.That(row.Processes.Single().FixLDS).IsEqualTo(loadMask);
      await Assert.That(row.Processes.Single().RemoveLDS).IsEqualTo(unloadMask);
      await Assert
        .That(() =>
          writer.CreateDatabaseRow(
            new MazakPartRow { PartName = part.PartName },
            "fixture",
            config with
            {
              LoadStationNumbers = [10, 40],
            }
          )
        )
        .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void BasicFromJob(bool useStartingOffset)
    {
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4, 5 }, new[] { 4, 5 } }
      );

      var job2 = CreateBasicStopsWithProg(
        uniq: "Job2",
        part: "Part2",
        numProc: 2,
        //process groups on the same pallet.
        pals: new[] { new[] { 4, 5 }, new[] { 4, 5 } }
      );

      var job3 = CreateBasicStopsWithProg(
        uniq: "Job3",
        part: "Part3",
        numProc: 1,
        pals: new[] { new[] { 20, 21 } }
      );

      var log = new List<string>();

      var dset = CreateReadSet();

      CreateProgram(dset, "1234");
      CreateFixture(dset, "unusedfixture");

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1, job2, job3 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg with
        {
          UseStartingOffsetForDueDate = useStartingOffset,
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );
      log.ShouldBeEmpty();

      CheckNewFixtures(
        pMap,
        new string[] { "F:3:1:1", "F:3:1:2", "F:3:2:1" },
        new[] { "unusedfixture", "Test" }
      );

      var trans = pMap.CreatePartPalletDatabaseRows(defaultMazakCfg);

      CheckPartProcessFromJob(trans, "Part1:3:1", 1, "F:3:1:1");
      CheckPartProcessFromJob(trans, "Part1:3:1", 2, "F:3:1:2");
      CheckPart(trans, "Part1:3:1", "Job1-Insight");

      CheckPartProcessFromJob(trans, "Part2:3:2", 1, "F:3:1:1");
      CheckPartProcessFromJob(trans, "Part2:3:2", 2, "F:3:1:2");
      CheckPart(trans, "Part2:3:2", "Job2-Insight");

      CheckPartProcessFromJob(trans, "Part3:3:3", 1, "F:3:2:1");
      CheckPart(trans, "Part3:3:3", "Job3-Insight");

      CheckPartProcess(trans, "Part4:3:4", 1, "F:3:2:1");
      CheckPart(trans, "Part4:3:4", "Job4-Insight");

      CheckPalletGroup(trans, 1, "F:3:1", 2, new int[] { 4, 5 });
      CheckPalletGroup(trans, 2, "F:3:2", 1, new int[] { 20, 21 });
      CheckPalletGroup(trans, 3, "F:3:3", 1, new int[] { 30, 31 });

      AssertPartsPalletsDeleted(trans);
    }

    [Test]
    public void TranslatesPalletNumbersWhenWriting()
    {
      // Job has FMS Insight pallet numbers (101, 102) which should be translated
      // to Mazak-internal numbers (1, 2) when writing to the database
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 1,
        pals: new[] { new[] { 101, 102 } }
      );

      var log = new List<string>();
      var dset = CreateReadSet();

      CreateProgram(dset, "1234");

      var mazakCfg = defaultMazakCfg with { StartingPalletNumber = 101 };

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>(),
        mazakCfg,
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );
      log.ShouldBeEmpty();

      var trans = pMap.CreatePartPalletDatabaseRows(mazakCfg);

      // Pallet numbers should be translated: 101 -> 1, 102 -> 2
      // Check each pallet row has the Mazak-internal pallet number
      trans.Pallets.Select(p => p.PalletNumber).OrderBy(p => p).ShouldBe(new[] { 1, 2 });
      trans.Pallets.ShouldAllBe(p => p.Fixture == "F:3:1:1");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void FromJobReuseOrIgnoreFixtures(bool useStartingOffset)
    {
      //proc 1 and proc 2 on same pallets
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 10, 11, 12 }, new[] { 10, 11, 12 } }
      );

      var job2 = CreateBasicStopsWithProg(
        uniq: "Job2",
        part: "Part2",
        numProc: 2,
        pals: new[] { new[] { 10, 11, 12 }, new[] { 10, 11, 12 } }
      );

      var job3 = CreateBasicStopsWithProg(
        uniq: "Job3",
        part: "Part3",
        numProc: 1,
        pals: new[] { new[] { 30, 31 } }
      );

      var log = new List<string>();

      var dset = CreateReadSet();
      var savedParts = new HashSet<string>();

      CreateProgram(dset, "1234");
      CreateFixture(dset, "unusedfixture");

      CreateFixture(dset, "F:4:2:30:1");
      CreatePallet(dset, pal: 30, fix: "F:4:2:30", 1, group: 1);
      CreatePallet(dset, pal: 31, fix: "F:4:2:30", 1, group: 1);
      CreatePart(dset, "oldpart1", "oldpart1:1", 1, "F:4:2:30");
      savedParts.Add("oldpart1:1");

      string pal30fix;
      if (useStartingOffset)
      {
        pal30fix = "F:3:3:1";
      }
      else
      {
        // reuse the existing one one
        pal30fix = "F:4:2:30:1";
      }

      // pallets 4, 5, 6 doesn't match the exsting so shouldn't be used in either case
      CreateFixture(dset, "F:4:3:4:1");
      CreatePart(dset, "oldpart2", "oldpart2:2", 1, "F:4:3:4");
      savedParts.Add("oldpart2:2");

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1, job2, job3 },
        3,
        dset,
        savedParts,
        defaultMazakCfg with
        {
          UseStartingOffsetForDueDate = useStartingOffset,
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );
      log.ShouldBeEmpty();

      if (useStartingOffset)
      {
        CheckNewFixtures(
          pMap,
          new string[] { "F:3:2:1", "F:3:2:2", "F:3:3:1" },
          new[] { "unusedfixture", "Test" }
        );
      }
      else
      {
        CheckNewFixtures(
          pMap,
          new string[]
          {
            "F:3:2:1",
            "F:3:2:2",
            // don't create one for pallets 30 and 31 "F:3:4:1",
          },
          new[] { "unusedfixture", "Test" }
        );
      }

      var trans = pMap.CreatePartPalletDatabaseRows(defaultMazakCfg);

      CheckPartProcessFromJob(trans, "Part1:3:1", 1, "F:3:2:1");
      CheckPartProcessFromJob(trans, "Part1:3:1", 2, "F:3:2:2");
      CheckPart(trans, "Part1:3:1", "Job1-Insight");

      CheckPartProcessFromJob(trans, "Part2:3:2", 1, "F:3:2:1");
      CheckPartProcessFromJob(trans, "Part2:3:2", 2, "F:3:2:2");
      CheckPart(trans, "Part2:3:2", "Job2-Insight");

      CheckPartProcessFromJob(trans, "Part3:3:3", 1, pal30fix);
      CheckPart(trans, "Part3:3:3", "Job3-Insight");

      CheckPalletGroup(trans, 2, "F:3:2", 2, new int[] { 10, 11, 12 });
      if (useStartingOffset)
      {
        CheckPalletGroup(trans, 3, "F:3:3", 1, new int[] { 30, 31 });
      }

      AssertPartsPalletsDeleted(trans);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void DifferentPallets(bool useStartingOffset)
    {
      //Test when processes have different pallet lists
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4, 5 }, new[] { 40, 50 } }
      );

      var job2 = CreateBasicStopsWithProg(
        uniq: "Job2",
        part: "Part2",
        numProc: 2,
        pals: new[] { new[] { 4, 5 }, new[] { 40, 50 } }
      );

      var job3 = CreateBasicStopsWithProg(
        uniq: "Job3",
        part: "Part3",
        numProc: 2,
        pals: new[] { new[] { 4, 5 }, new[] { 30, 31 } }
      );

      var log = new List<string>();

      var dset = new MazakTestData();
      CreateProgram(dset, "1234");

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1, job2, job3 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg with
        {
          UseStartingOffsetForDueDate = useStartingOffset,
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );
      log.ShouldBeEmpty();

      CheckNewFixtures(pMap, new string[] { "F:3:1:1", "F:3:2:2", "F:3:3:2" });

      var trans = pMap.CreatePartPalletDatabaseRows(defaultMazakCfg);

      CheckPartProcessFromJob(trans, "Part1:3:1", 1, "F:3:1:1");
      CheckPartProcessFromJob(trans, "Part1:3:1", 2, "F:3:2:2");
      CheckPart(trans, "Part1:3:1", "Job1-Insight");

      CheckPartProcessFromJob(trans, "Part2:3:2", 1, "F:3:1:1");
      CheckPartProcessFromJob(trans, "Part2:3:2", 2, "F:3:2:2");
      CheckPart(trans, "Part2:3:2", "Job2-Insight");

      CheckPartProcessFromJob(trans, "Part3:3:3", 1, "F:3:1:1");
      CheckPartProcessFromJob(trans, "Part3:3:3", 2, "F:3:3:2");
      CheckPart(trans, "Part3:3:3", "Job3-Insight");

      CheckSingleProcPalletGroup(trans, 1, "F:3:1:1", new int[] { 4, 5 });
      CheckSingleProcPalletGroup(trans, 2, "F:3:2:2", new int[] { 40, 50 });
      CheckSingleProcPalletGroup(trans, 3, "F:3:3:2", new int[] { 30, 31 });

      AssertPartsPalletsDeleted(trans);
    }

    [Test]
    public void ManualFixtureAssignment()
    {
      //each process uses different faces
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4, 5 }, new[] { 4, 5 } },
        fixtures: new[] { ("fixAA", 1), ("fixAA", 2) }
      );

      var job2 = CreateBasicStopsWithProg(
        uniq: "Job2",
        part: "Part2",
        numProc: 2,
        pals: new[] { new[] { 4, 5 }, new[] { 4, 5 } },
        fixtures: new[] { ("fixAA", 1), ("fixAA", 2) }
      );

      //job3 uses separate fixture than job 4
      var job3 = CreateBasicStopsWithProg(
        uniq: "Job3",
        part: "Part3",
        numProc: 1,
        pals: new[] { new[] { 20, 21 } },
        fixtures: new[] { ("fix3", 1) }
      );

      var job4 = CreateBasicStopsWithProg(
        uniq: "Job4",
        part: "Part3",
        numProc: 1,
        pals: new[] { new[] { 20, 21 } },
        fixtures: new[] { ("fix4", 1) } // different than job3
      );

      var log = new List<string>();
      var dset = CreateReadSet();
      CreateProgram(dset, "1234");

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1, job2, job3, job4 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg with
        {
          UseStartingOffsetForDueDate = true,
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );
      log.ShouldBeEmpty();

      CheckNewFixtures(
        pMap,
        new string[] { "F:3:1:fixAA:1", "F:3:1:fixAA:2", "F:3:2:fix3:1", "F:3:3:fix4:1" },
        new[] { "Test" }
      );

      var trans = pMap.CreatePartPalletDatabaseRows(defaultMazakCfg);

      CheckPartProcessFromJob(trans, "Part1:3:1", 1, "F:3:1:fixAA:1");
      CheckPartProcessFromJob(trans, "Part1:3:1", 2, "F:3:1:fixAA:2");
      CheckPart(trans, "Part1:3:1", "Job1-Insight");

      CheckPartProcessFromJob(trans, "Part2:3:2", 1, "F:3:1:fixAA:1");
      CheckPartProcessFromJob(trans, "Part2:3:2", 2, "F:3:1:fixAA:2");
      CheckPart(trans, "Part2:3:2", "Job2-Insight");

      CheckPartProcessFromJob(trans, "Part3:3:3", 1, "F:3:2:fix3:1");
      CheckPart(trans, "Part3:3:3", "Job3-Insight");

      CheckPartProcessFromJob(trans, "Part3:3:4", 1, "F:3:3:fix4:1");
      CheckPart(trans, "Part3:3:4", "Job4-Insight");

      CheckPalletGroup(trans, 1, new[] { "F:3:1:fixAA:1", "F:3:1:fixAA:2" }, new int[] { 4, 5 });
      CheckPalletGroup(trans, 2, new[] { "F:3:2:fix3:1" }, new int[] { 20, 21 });
      CheckPalletGroup(trans, 3, new[] { "F:3:3:fix4:1" }, new int[] { 20, 21 });

      AssertPartsPalletsDeleted(trans);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public void SortsFixtureGroupsBySimStartingTime(bool useStartingOffset, bool sharePallets)
    {
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4, 5 }, new[] { 4, 5 } },
        simStart: new DateTime(2020, 08, 20, 3, 4, 5, DateTimeKind.Utc)
      );

      var job2 = CreateBasicStopsWithProg(
        uniq: "Job2",
        part: "Part2",
        numProc: 2,
        //process groups on the same pallet.
        pals: new[] { new[] { 4, 5 }, new[] { 4, 5 } },
        simStart: new DateTime(2020, 08, 10, 3, 4, 5, DateTimeKind.Utc)
      );

      var job3 = CreateBasicStopsWithProg(
        uniq: "Job3",
        part: "Part3",
        numProc: 2,
        simStart: new DateTime(2020, 08, 15, 3, 4, 5, DateTimeKind.Utc),
        pals: sharePallets
          ? new[] { new[] { 4, 5, 6 }, new[] { 4, 5, 6 } }
          : new[] { new[] { 10, 11 }, new[] { 10, 11 } }
      );

      // job3 is between job2 and job1 in simulated starting time, and if sharePallets is true also has an extra pallet 6
      var log = new List<string>();
      var dset = CreateReadSet();
      CreateProgram(dset, "1234");

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1, job2, job3 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg with
        {
          UseStartingOffsetForDueDate = useStartingOffset,
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );
      log.ShouldBeEmpty();

      string part1BaseFix,
        part2BaseFix,
        part3BaseFix;
      if (useStartingOffset && sharePallets)
      {
        // creates three different groups
        CheckNewFixtures(
          pMap,
          new string[] { "F:3:1:1", "F:3:1:2", "F:3:2:1", "F:3:2:2", "F:3:3:1", "F:3:3:2" },
          new[] { "Test" }
        );
        part2BaseFix = "F:3:1";
        part3BaseFix = "F:3:2";
        part1BaseFix = "F:3:3";
      }
      else
      {
        // creates only two groups
        CheckNewFixtures(
          pMap,
          new string[] { "F:3:1:1", "F:3:1:2", "F:3:2:1", "F:3:2:2" },
          new[] { "Test" }
        );
        part2BaseFix = "F:3:1";
        part3BaseFix = "F:3:2";
        part1BaseFix = "F:3:1";
      }

      var trans = pMap.CreatePartPalletDatabaseRows(defaultMazakCfg);

      CheckPartProcessFromJob(trans, "Part1:3:1", 1, part1BaseFix + ":1");
      CheckPartProcessFromJob(trans, "Part1:3:1", 2, part1BaseFix + ":2");
      CheckPart(trans, "Part1:3:1", "Job1-Insight");

      CheckPartProcessFromJob(trans, "Part2:3:2", 1, part2BaseFix + ":1");
      CheckPartProcessFromJob(trans, "Part2:3:2", 2, part2BaseFix + ":2");
      CheckPart(trans, "Part2:3:2", "Job2-Insight");

      CheckPartProcessFromJob(trans, "Part3:3:3", 1, part3BaseFix + ":1");
      CheckPartProcessFromJob(trans, "Part3:3:3", 2, part3BaseFix + ":2");
      CheckPart(trans, "Part3:3:3", "Job3-Insight");

      CheckPalletGroup(trans, 1, new[] { "F:3:1:1", "F:3:1:2" }, new int[] { 4, 5 });

      if (sharePallets)
      {
        CheckPalletGroup(trans, 2, new[] { "F:3:2:1", "F:3:2:2" }, new int[] { 4, 5, 6 });
      }
      else
      {
        CheckPalletGroup(trans, 2, new[] { "F:3:2:1", "F:3:2:2" }, new int[] { 10, 11 });
      }

      if (useStartingOffset && sharePallets)
      {
        CheckPalletGroup(trans, 3, new[] { "F:3:3:1", "F:3:3:2" }, new int[] { 4, 5 });
      }

      AssertPartsPalletsDeleted(trans);
    }

    [Test]
    public void DeleteUnusedPartsPals()
    {
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4, 5 }, new[] { 40, 50 } }
      );

      var dset = CreateReadSet();
      CreateFixture(dset, "aaaa:1");
      CreatePart(dset, "uniq1", "part1:1:1", 1, "aaaa");
      CreatePart(dset, "uniq2", "part2:1:1", 1, "Test");
      CreatePallet(dset, 5, "aaaa", 1, group: 1); // this should be deleted since part1:1:1 is being deleted
      CreatePallet(dset, 6, "Test", 1, group: 2); // this should be kept because part2:1:1 is being kept
      CreateProgram(dset, "1234");

      var log = new List<string>();
      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>() { "part2:1:1" },
        defaultMazakCfg with
        {
          UseStartingOffsetForDueDate = false,
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );
      log.ShouldBeEmpty();

      var del = pMap.DeleteOldPalletRows();
      del.Pallets.ShouldBe(
        new[]
        {
          new MazakPalletRow()
          {
            PalletNumber = 5,
            Fixture = "aaaa:1",
            Command = MazakWriteCommand.Delete,
            FixtureGroupV2 = 1,
          },
        }
      );
      del.Parts.ShouldBeEmpty();
      del.Fixtures.ShouldBeEmpty();
      del.Schedules.ShouldBeEmpty();

      del = pMap.DeleteOldPartRows();
      del.Parts.ToList()
        .ShouldBeEquivalentTo(
          new List<MazakPartRow>()
          {
            dset.TestParts[0] with
            {
              Command = MazakWriteCommand.Delete,
              TotalProcess = dset.TestParts[0].Processes.Count(),
              Processes = new List<MazakPartProcessRow>(),
            },
          }
        );
      del.Pallets.ShouldBeEmpty();
      del.Fixtures.ShouldBeEmpty();
      del.Schedules.ShouldBeEmpty();
    }

    [Test]
    public void ErrorsOnMissingProgram()
    {
      //Test when processes have different pallet lists
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4 }, new[] { 40 } }
      );

      var dset = CreateReadSet();

      var log = new List<string>();
      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg with
        {
          UseStartingOffsetForDueDate = false,
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) =>
        {
          if (p == "1234" && r == null)
          {
            return null;
          }
          else
          {
            throw new Exception("Unexpected program lookup");
          }
        },
        errors: log
      );

      log.ShouldBe(
        new[]
        {
          // one for each process
          "Part Part1 program 1234 does not exist in the cell controller.",
        }
      );
    }

    [Test]
    public void ErrorsOnPartialBasketSplitConfiguration()
    {
      var baseJob = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4 }, new[] { 10 } }
      );
      var job1 = baseJob with
      {
        Processes =
        [
          baseJob.Processes[0] with
          {
            BasketLoadStations = [11],
            BasketUnloadStations = [12],
          },
          baseJob.Processes[1],
        ],
      };

      var log = new List<string>();
      var dset = CreateReadSet();
      CreateProgram(dset, "1234");

      ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg,
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );

      log.ShouldContain(
        "Job Job1 must specify BasketLoadStations and BasketUnloadStations for every process or none. Missing basket stations on processes 2."
      );
    }

    [Test]
    public void ErrorsOnPartialQueueSplitConfiguration()
    {
      var baseJob = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 3,
        pals: new[] { new[] { 4 }, new[] { 10 }, new[] { 12 } }
      );
      var job1 = baseJob with
      {
        Processes =
        [
          baseJob.Processes[0] with
          {
            Paths = [baseJob.Processes[0].Paths[0] with { OutputQueue = "q1" }],
          },
          baseJob.Processes[1] with
          {
            Paths =
            [
              baseJob.Processes[1].Paths[0] with
              {
                InputQueue = "q2",
                OutputQueue = "shared",
              },
            ],
          },
          baseJob.Processes[2] with
          {
            Paths = [baseJob.Processes[2].Paths[0] with { InputQueue = "shared" }],
          },
        ],
      };

      var log = new List<string>();
      var dset = CreateReadSet();
      CreateProgram(dset, "1234");
      var settings = new FMSSettings();
      settings.Queues.Add("q1", new QueueInfo() { Role = QueueRole.RawMaterial });
      settings.Queues.Add("q2", new QueueInfo() { Role = QueueRole.RawMaterial });
      settings.Queues.Add("shared", new QueueInfo() { Role = QueueRole.RawMaterial });

      ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg,
        fmsSettings: settings,
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );

      log.ShouldContain(
        "Job Job1 must use differing output and input queues for every consecutive process pair or none when enabling split Mazak schedules. Differing pairs start at processes 1."
      );
    }

    [Test]
    public void ErrorsOnMultiPathSplitConfiguration()
    {
      var baseJob = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4 }, new[] { 10 } }
      );
      var extraPath = baseJob.Processes[0].Paths[0] with { PalletNums = [20] };
      var job1 = baseJob with
      {
        Processes =
        [
          baseJob.Processes[0] with
          {
            BasketLoadStations = [11],
            BasketUnloadStations = [12],
            Paths = [baseJob.Processes[0].Paths[0], extraPath],
          },
          baseJob.Processes[1] with
          {
            BasketLoadStations = [13],
            BasketUnloadStations = [14],
          },
        ],
      };

      var log = new List<string>();
      var dset = CreateReadSet();
      CreateProgram(dset, "1234");

      ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg,
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );

      log.ShouldContain(
        "Job Job1 uses split Mazak schedules and must have exactly one path per process. Multiple paths found on processes 1."
      );
    }

    [Test]
    [Arguments(null, 1)]
    [Arguments("test-fixture", null)]
    [Arguments("test-fixture", 0)]
    [Arguments("test-fixture", 1)]
    public void CreatesSplitPartsForBasketConfiguredJob(string fixture, int? subgroup)
    {
      var baseJob = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4 }, new[] { 10 } },
        fixtures: [("test-fixture", 1), ("test-fixture", 1)]
      );
      var job1 = baseJob with
      {
        Processes =
        [
          baseJob.Processes[0] with
          {
            BasketLoadStations = [11],
            BasketUnloadStations = [12],
          },
          baseJob.Processes[1] with
          {
            BasketLoadStations = [13],
            BasketUnloadStations = [14],
            Paths = [baseJob.Processes[1].Paths[0] with { Fixture = fixture, Face = subgroup }],
          },
        ],
      };

      var log = new List<string>();
      var dset = CreateReadSet();
      CreateProgram(dset, "1234");

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg,
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );
      if (fixture is null || subgroup is not > 0)
      {
        log.ShouldContain(
          "Job Job1 uses split Mazak schedules and must specify a fixture and positive subgroup for each process. Missing fixture or subgroup on processes 2."
        );
        return;
      }
      log.ShouldBeEmpty();

      var trans = pMap.CreatePartPalletDatabaseRows(defaultMazakCfg);
      trans.Parts.Count.ShouldBe(2);

      trans
        .Parts.OrderBy(p => p.Comment)
        .Select(p => new
        {
          p.Comment,
          p.PartName,
          ProcNums = p.Processes.Select(proc => proc.ProcessNumber).ToList(),
        })
        .ToList()
        .ShouldBeEquivalentTo(
          new[]
          {
            new
            {
              Comment = "Job1-1-1-InsightS",
              PartName = "Part1:3:1:1",
              ProcNums = new[] { 1 }.ToList(),
            },
            new
            {
              Comment = "Job1-2-1-InsightS",
              PartName = "Part1:3:2:2",
              ProcNums = new[] { 1 }.ToList(),
            },
          }.ToList()
        );
    }

    [Test]
    public void SplitPartsCreatedByProcessDelegateUseOriginalJobProcess()
    {
      var baseJob = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4 }, new[] { 10 } },
        fixtures: [("test-fixture", 1), ("test-fixture", 1)]
      );
      var job1 = baseJob with
      {
        Processes =
        [
          baseJob.Processes[0] with
          {
            BasketLoadStations = [11],
            BasketUnloadStations = [12],
          },
          baseJob.Processes[1] with
          {
            BasketLoadStations = [13],
            BasketUnloadStations = [14],
          },
        ],
      };

      var log = new List<string>();
      var dset = CreateReadSet();
      CreateProgram(dset, "1234");

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg with
        {
          ProcessFromJob = (parent, process, path, prog) =>
            new MazakProcessFromJob(parent, process, path, prog),
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );
      log.ShouldBeEmpty();

      var trans = pMap.CreatePartPalletDatabaseRows(defaultMazakCfg);

      CheckPartProcessFromJob(trans, "Part1:3:1:1", 1, "F:3:1:test-fixture:1");
      CheckPart(trans, "Part1:3:1:1", "Job1-1-1-InsightS");
      CheckPartProcessFromJob(trans, "Part1:3:2:2", 1, "F:3:2:test-fixture:1");
      CheckPart(trans, "Part1:3:2:2", "Job1-2-1-InsightS");
    }

    [Test]
    public void CreatesSplitQueueSeparatedAndCombinedPartsTogether()
    {
      var splitBase = CreateBasicStopsWithProg(
        uniq: "SplitJob",
        part: "SplitPart",
        numProc: 2,
        pals: new[] { new[] { 4 }, new[] { 10 } },
        fixtures: [("test-fixture", 1), ("test-fixture", 1)]
      );
      var splitJob = splitBase with
      {
        Processes =
        [
          splitBase.Processes[0] with
          {
            Paths = [splitBase.Processes[0].Paths[0] with { OutputQueue = "q1" }],
          },
          splitBase.Processes[1] with
          {
            Paths = [splitBase.Processes[1].Paths[0] with { InputQueue = "q2" }],
          },
        ],
      };
      var combinedJob = CreateBasicStopsWithProg(
        uniq: "CombinedJob",
        part: "CombinedPart",
        numProc: 1,
        pals: new[] { new[] { 20 } }
      );

      var log = new List<string>();
      var dset = CreateReadSet();
      CreateProgram(dset, "1234");

      var settings = new FMSSettings();
      settings.Queues.Add("q1", new QueueInfo() { Role = QueueRole.RawMaterial });
      settings.Queues.Add("q2", new QueueInfo() { Role = QueueRole.RawMaterial });

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { splitJob, combinedJob },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg,
        fmsSettings: settings,
        lookupProgram: (p, r) => throw new Exception("Unexpected program lookup"),
        errors: log
      );
      log.ShouldBeEmpty();

      var trans = pMap.CreatePartPalletDatabaseRows(defaultMazakCfg);
      trans.Parts.Count.ShouldBe(3);
      trans
        .Parts.Select(p => p.Comment)
        .OrderBy(c => c)
        .ShouldBe(["CombinedJob-Insight", "SplitJob-1-1-InsightS", "SplitJob-2-1-InsightS"]);
    }

    [Test]
    public void CreatesPrograms()
    {
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 4,
        pals: new[] { new[] { 4 }, new[] { 10 }, new[] { 10 }, new[] { 3 } },
        // repeat program to check if only adds once
        progs: new[] { ("aaa", (int?)null), ("bbb", 7), ("ccc", 9), ("aaa", null) }
      );

      var log = new List<string>();
      var dset = new MazakTestData();

      CreatePart(
        dset,
        "OldJob",
        "Part:1",
        1,
        "fix",
        System.IO.Path.Combine("theprogdir", "rev7", "ccc.EIA")
      );

      CreateProgram(dset, System.IO.Path.Combine("theprogdir", "rev7", "ccc.EIA"), "Insight:7:ccc"); // 7 is used by OldJob part
      CreateProgram(dset, System.IO.Path.Combine("theprogdir", "rev8", "ccc.EIA"), "Insight:8:ccc"); // 8 is not used, should be deleted
      CreateProgram(dset, System.IO.Path.Combine("theprogdir", "rev9", "ccc.EIA"), "Insight:9:ccc"); // 9 is used by new job, should not be deleted
      CreateProgram(dset, System.IO.Path.Combine("theprogdir", "rev7", "ddd.EIA"), "Insight:7:ddd"); // latest revision of unused program, should be kept

      var lookupProgram = Substitute.For<Func<string, long?, ProgramRevision>>();
      lookupProgram("aaa", null)
        .Returns(new ProgramRevision() { ProgramName = "aaa", Revision = 3 });
      lookupProgram("bbb", 7).Returns(new ProgramRevision() { ProgramName = "bbb", Revision = 7 });
      lookupProgram("ccc", 9).Returns(new ProgramRevision() { ProgramName = "ccc", Revision = 9 });

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg with
        {
          DBType = MazakDbType.MazakSmooth,
          UseStartingOffsetForDueDate = false,
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: lookupProgram,
        errors: log
      );
      log.ShouldBeEmpty();

      var getProgramCt = Substitute.For<Func<string, long, string>>();
      getProgramCt("aaa", 3).Returns("aaa 3 ct");
      getProgramCt("bbb", 7).Returns("bbb 7 ct");

      pMap.AddFixtureAndProgramDatabaseRows(getProgramCt, "theprogdir")
        .Programs.ShouldBe(
          new[]
          {
            new NewMazakProgram()
            {
              Command = MazakWriteCommand.Add,
              MainProgram = System.IO.Path.Combine("theprogdir", "rev3", "aaa.EIA"),
              Comment = "Insight:3:aaa",
              ProgramName = "aaa",
              ProgramRevision = 3,
              ProgramContent = "aaa 3 ct",
            },
            new NewMazakProgram()
            {
              Command = MazakWriteCommand.Add,
              MainProgram = System.IO.Path.Combine("theprogdir", "rev7", "bbb.EIA"),
              Comment = "Insight:7:bbb",
              ProgramName = "bbb",
              ProgramRevision = 7,
              ProgramContent = "bbb 7 ct",
            },
          }
        );
      pMap.DeleteFixtureAndProgramDatabaseRows()
        .Programs.ShouldBe(
          new[]
          {
            new NewMazakProgram()
            {
              Command = MazakWriteCommand.Delete,
              MainProgram = System.IO.Path.Combine("theprogdir", "rev8", "ccc.EIA"),
              Comment = "Insight:8:ccc",
            },
            // ccc rev9 already exists, should not be added
          }
        );

      var trans = pMap.CreatePartPalletDatabaseRows(defaultMazakCfg);

      trans
        .Parts.First()
        .Processes.Select(p => (proc: p.ProcessNumber, prog: p.MainProgram))
        .ShouldBe(
          new[]
          {
            (1, System.IO.Path.Combine("theprogdir", "rev3", "aaa.EIA")),
            (2, System.IO.Path.Combine("theprogdir", "rev7", "bbb.EIA")),
            (3, System.IO.Path.Combine("theprogdir", "rev9", "ccc.EIA")),
            (4, System.IO.Path.Combine("theprogdir", "rev3", "aaa.EIA")),
          }
        );
    }

    [Test]
    public void ErrorsOnSharedFixture()
    {
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 4,
        pals:
        [
          [4],
          [10],
          [10],
          [3],
        ]
      );

      var log = new List<string>();
      var dset = new MazakTestData();

      CreatePart(dset, "OldJob", "Part1", 1, "fix");

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg with
        {
          DBType = MazakDbType.MazakSmooth,
          UseStartingOffsetForDueDate = false,
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: (_, _) => null,
        errors: log
      );
      log.ShouldBe(
        new[]
        {
          "Non-Insight part Part1 in the Mazak cell controller is using an Insight fixture fix:1.  Please edit the part in the cell controller to not use an Insight fixture.",
          "Part Part1 program 1234 does not exist in the cell controller.",
        }
      );
    }

    [Test]
    public void ErrorsOnMissingManagedProgram()
    {
      var job1 = CreateBasicStopsWithProg(
        uniq: "Job1",
        part: "Part1",
        numProc: 2,
        pals: new[] { new[] { 4 }, new[] { 10 } },
        progs: new[] { ("aaa", (int?)null), ("bbb", 7) }
      );

      var log = new List<string>();
      var dset = new MazakTestData();

      // create bbb with older revision
      CreateProgram(dset, System.IO.Path.Combine("theprogdir", "rev6", "bbb.EIA"), "Insight:6:bbb");

      var lookupProgram = Substitute.For<Func<string, long?, ProgramRevision>>();
      lookupProgram("aaa", null)
        .Returns(new ProgramRevision() { ProgramName = "aaa", Revision = 3 });
      lookupProgram("bbb", 7).Returns((ProgramRevision)null);

      var pMap = ConvertJobsToMazakParts.JobsToMazak(
        new Job[] { job1 },
        3,
        dset,
        new HashSet<string>(),
        defaultMazakCfg with
        {
          DBType = MazakDbType.MazakSmooth,
          UseStartingOffsetForDueDate = false,
        },
        fmsSettings: new FMSSettings(),
        lookupProgram: lookupProgram,
        errors: log
      );

      log.ShouldBe(new[] { "Part Part1 program bbb rev7 does not exist in the cell controller." });
    }

    #region Checking
    private record MazakTestData : MazakAllData
    {
      public List<MazakPartRow> TestParts { get; } = new List<MazakPartRow>();
      public List<MazakFixtureRow> TestFixtures { get; } = new List<MazakFixtureRow>();
      public List<MazakPalletRow> TestPallets { get; } = new List<MazakPalletRow>();
      public List<MazakScheduleRow> TestSchedules { get; } = new List<MazakScheduleRow>();
      public List<MazakProgramRow> TestPrograms { get; } = new List<MazakProgramRow>();

      public MazakTestData()
      {
        Schedules = TestSchedules;
        Parts = TestParts;
        Fixtures = TestFixtures;
        Pallets = TestPallets;
        MainPrograms = TestPrograms;
      }
    }

    private MazakTestData CreateReadSet()
    {
      var dset = new MazakTestData();
      CreateFixture(dset, "Test");
      return dset;
    }

    private void CreatePart(
      MazakTestData dset,
      string unique,
      string name,
      int numProc,
      string fix,
      string program = null
    )
    {
      var pRow = new MazakPartRow() { Comment = "comment -Insight", PartName = name };
      dset.TestParts.Add(pRow);

      for (int proc = 1; proc <= numProc; proc++)
      {
        pRow.Processes.Add(
          new MazakPartProcessRow()
          {
            ProcessNumber = proc,
            Fixture = fix + ":" + proc.ToString(),
            PartName = name,
            MainProgram = program,
          }
        );
      }
    }

    private void CreateFixture(MazakTestData dset, string name)
    {
      dset.TestFixtures.Add(new MazakFixtureRow() { Comment = "Insight", FixtureName = name });
    }

    private void CreatePallet(MazakTestData dset, int pal, string fix, int numProc, int group)
    {
      for (int i = 1; i <= numProc; i++)
      {
        dset.TestPallets.Add(
          new MazakPalletRow()
          {
            Fixture = fix + ":" + i.ToString(),
            PalletNumber = pal,
            FixtureGroupV2 = group,
          }
        );
      }
    }

    private void CreateProgram(MazakTestData dset, string program, string comment = "")
    {
      dset.TestPrograms.Add(new MazakProgramRow() { MainProgram = program, Comment = comment });
    }

    private Job CreateBasicStopsWithProg(
      string uniq,
      string part,
      int numProc,
      int[][] pals,
      (string fix, int face)[] fixtures = null,
      DateTime? simStart = null,
      (string prog, int? rev)[] progs = null
    )
    {
      return new Job()
      {
        Cycles = 0,
        UniqueStr = uniq,
        PartName = part,
        RouteStartUTC = DateTime.MinValue,
        RouteEndUTC = DateTime.MinValue,
        Archived = false,
        Processes = Enumerable
          .Range(1, numProc)
          .Select(p => new ProcessInfo()
          {
            Paths = ImmutableList.Create(
              new ProcPathInfo()
              {
                PalletNums = [.. pals[p - 1]],
                SimulatedStartingUTC = (p == 1 ? simStart : null) ?? DateTime.MinValue,
                SimulatedAverageFlowTime = TimeSpan.Zero,
                Load = [1],
                Unload = [1],
                Stops = ImmutableList.Create(
                  new MachiningStop()
                  {
                    StationGroup = "machine",
                    Stations = [1],
                    Program = progs?[p - 1].prog ?? "1234",
                    ProgramRevision = progs?[p - 1].rev,
                    ExpectedCycleTime = TimeSpan.Zero,
                  }
                ),
                Fixture = fixtures?[p - 1].fix,
                Face = fixtures?[p - 1].face,
                PartsPerPallet = 1,
                ExpectedLoadTime = TimeSpan.Zero,
                ExpectedUnloadTime = TimeSpan.Zero,
              }
            ),
          })
          .ToImmutableList(),
      };
    }

    private void CheckNewFixtures(
      MazakJobs map,
      ICollection<string> newFix,
      ICollection<string> delFix = null
    )
    {
      var add = newFix
        .Select(f => new MazakFixtureRow()
        {
          FixtureName = f,
          Comment = "Insight",
          Command = MazakWriteCommand.Add,
        })
        .ToList();
      var del = (delFix ?? Enumerable.Empty<string>())
        .Select(f => new MazakFixtureRow()
        {
          FixtureName = f,
          Comment = "Insight",
          Command = MazakWriteCommand.Delete,
        })
        .ToList();

      var actions = map.AddFixtureAndProgramDatabaseRows(
        (p, r) => throw new Exception("Unexpected program lookup"),
        "C:\\NCProgs"
      );
      actions.Fixtures.ShouldBe(add);
      actions.Schedules.ShouldBeEmpty();
      actions.Parts.ShouldBeEmpty();
      actions.Pallets.ShouldBeEmpty();
      actions.Programs.ShouldBeEmpty();

      actions = map.DeleteFixtureAndProgramDatabaseRows();
      actions
        .Fixtures.OrderBy(e => e.FixtureName)
        .ToList()
        .ShouldBeEquivalentTo(del.OrderBy(e => e.FixtureName).ToList());
      actions.Schedules.ShouldBeEmpty();
      actions.Parts.ShouldBeEmpty();
      actions.Pallets.ShouldBeEmpty();
      actions.Programs.ShouldBeEmpty();
    }

    private static string ConvertMask(string mask) =>
      Enumerable.Range(0, mask.Length).Where(i => mask[i] != '0').Sum(i => 1 << i).ToString();

    private void CheckPartProcess(MazakWriteData dset, string part, int proc, string fixture)
    {
      CheckPartProcess(dset, part, proc, fixture, "0000000000", "0000000000", "00000000");
    }

    private void CheckPartProcessFromJob(MazakWriteData dset, string part, int proc, string fixture)
    {
      //checks stuff created with AddBasicStopsWithProg
      CheckPartProcess(dset, part, proc, fixture, "1000000000", "1000000000", "10000000");
    }

    private void CheckPartProcess(
      MazakWriteData dset,
      string part,
      int proc,
      string fixture,
      string fix,
      string rem,
      string cut
    )
    {
      foreach (var mpart in dset.Parts)
      {
        if (mpart.PartName != part)
          continue;
        foreach (var row in mpart.Processes)
        {
          if (row.PartName == part && row.ProcessNumber == proc)
          {
            row.Fixture.ShouldBe(fixture, "on " + part);
            row.FixLDS.ShouldBe(ConvertMask(fix), "on " + part);
            row.RemoveLDS.ShouldBe(ConvertMask(rem), "on " + part);
            row.CutMc.ShouldBe(ConvertMask(cut), "on " + part);
            mpart.Processes.Remove(row);
            break;
          }
        }
      }
    }

    private void CheckPart(MazakWriteData dset, string part, string comment)
    {
      foreach (var row in dset.Parts)
      {
        if (row.PartName == part)
        {
          row.Comment.ShouldBe(comment);
          row.Processes.ShouldBeEmpty();
          ((List<MazakPartRow>)dset.Parts).Remove(row);
          break;
        }
      }
    }

    private void CheckSingleProcPalletGroup(
      MazakWriteData dset,
      int groupNum,
      string fix,
      IList<int> pals
    )
    {
      foreach (int pal in pals)
      {
        CheckPallet(dset, fix, pal, groupNum);
      }
    }

    private void CheckPalletGroup(
      MazakWriteData dset,
      int groupNum,
      string fix,
      int numProc,
      IList<int> pals
    )
    {
      CheckPalletGroup(
        dset,
        groupNum,
        Enumerable.Range(1, numProc).Select(i => fix + ":" + i.ToString()),
        pals
      );
    }

    private void CheckPalletGroup(
      MazakWriteData dset,
      int groupNum,
      IEnumerable<string> fixs,
      IList<int> pals
    )
    {
      foreach (int pal in pals)
      {
        foreach (var fix in fixs)
        {
          CheckPallet(dset, fix, pal, groupNum);
        }
      }
    }

    private void CheckPallet(MazakWriteData dset, string fix, int pal, int expectedFixGroup)
    {
      foreach (var row in dset.Pallets.ToList())
      {
        if (row.PalletNumber == pal && row.Fixture == fix)
        {
          row.FixtureGroupV2.ShouldBe(expectedFixGroup);
          ((List<MazakPalletRow>)dset.Pallets).Remove(row);
        }
      }
    }

    private void AssertPartsPalletsDeleted(MazakWriteData dset)
    {
      dset.Parts.ShouldBeEmpty();
      dset.Pallets.ShouldBeEmpty();
      dset.Fixtures.ShouldBeEmpty();
    }
    #endregion
  }
}
