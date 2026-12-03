using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using BlackMaple.MachineFramework;
using MazakMachineInterface;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace BlackMaple.FMSInsight.Mazak.Tests;

public class LoadStationMapSpec
{
  [Test]
  public async Task ConfigurationUsesExplicitListPosition()
  {
    var values = new Dictionary<string, string>
    {
      ["Mazak:Smooth Version"] = "true",
      ["Mazak:Proxy DB Url"] = "http://localhost:5200",
      ["Mazak:Load Station Numbers"] = "10, 30",
    };
    var config = MazakConfig.Load(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    await Assert.That(config.TranslateLoadStationNumber(2)).IsEqualTo(30);
    await Assert.That(config.InverseLoadStationNumber(30)).IsEqualTo(2);
    await Assert
      .That(() => config.TranslateLoadStationNumber(3))
      .Throws<ArgumentOutOfRangeException>();
    await Assert
      .That(() => config.InverseLoadStationNumber(20))
      .Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task ExplicitMapRejectsAmbiguousOrInvalidIdentity()
  {
    foreach (
      var numbers in new ImmutableList<int>[]
      {
        [],
        [10, 10],
        [0],
        [-1],
        [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11],
      }
    )
      await Assert
        .That(() =>
          new MazakConfig { DBType = MazakDbType.MazakSmooth, LoadStationNumbers = numbers }
        )
        .Throws<ArgumentException>();
  }

  [Test]
  public async Task StationPoliciesRejectMissingResolverAndUnmappedStations()
  {
    var native = Substitute.For<IMazakDB>();
    var settings = new FMSSettings();
    var valid = new MazakConfig
    {
      DBType = MazakDbType.MazakSmooth,
      LoadStationNumbers = [10, 30],
      LoadStationsRequiringResolution = [30],
      ResolveLoadUnloadTransaction = (_, _) => new MazakLoadUnloadResolution.NotApplicable(),
      TrailingLoadUnloadQuietPeriods = ImmutableDictionary<int, TimeSpan>.Empty.Add(
        30,
        TimeSpan.FromSeconds(15)
      ),
    };
    foreach (
      var invalid in new[]
      {
        valid with
        {
          ResolveLoadUnloadTransaction = null,
        },
        valid with
        {
          LoadStationsRequiringResolution = [2],
        },
        valid with
        {
          LoadStationNumbers = null,
          LoadStationsRequiringResolution = [0],
        },
        valid with
        {
          TrailingLoadUnloadQuietPeriods = ImmutableDictionary<int, TimeSpan>.Empty.Add(
            2,
            TimeSpan.FromSeconds(15)
          ),
        },
        valid with
        {
          TrailingLoadUnloadQuietPeriods = ImmutableDictionary<int, TimeSpan>.Empty.Add(
            30,
            TimeSpan.Zero
          ),
        },
      }
    )
      await Assert.That(() => new MazakSync(native, settings, invalid)).Throws<ArgumentException>();

    using var sync = new MazakSync(native, settings, valid);
  }
}
