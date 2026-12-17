using System.Linq;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Services.Managers.Wcs;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>The bands of a coverage as GetCoverage answers them, and the band subsets that name them.</summary>
[TestFixture]
public class WcsCoverageBandsTests
{
    private static WcsRasterInfo Info(int bandCount, params string[] names) => new(100, 80, bandCount, names);

    [Test]
    public void ARasterWithoutAnAlphaBand_GetsTheOneGetCoverageAdds()
    {
        var bands = WcsCoverageBands.From(Info(3, "Red", "Green", "Blue"));

        bands.Names.ShouldBe(["Red", "Green", "Blue", "alpha"]);
        bands.Count.ShouldBe(4);
        bands.AppendsAlpha.ShouldBeTrue();
    }

    [Test]
    public void ARasterWithItsOwnAlphaBand_IsListedAsItIs()
    {
        var bands = WcsCoverageBands.From(Info(4, "Red", "Green", "Blue", "Alpha"));

        bands.Names.ShouldBe(["Red", "Green", "Blue", "Alpha"]);
        bands.AppendsAlpha.ShouldBeFalse();
    }

    [Test]
    public void ABandTheListDoesNotName_IsTheAlphaBandOfTheRaster()
    {
        var bands = WcsCoverageBands.From(Info(3, "Gray", "NIR"));

        bands.Names.ShouldBe(["Gray", "NIR", "Alpha"]);
        bands.AppendsAlpha.ShouldBeFalse();
    }

    [Test]
    public void ALastBandWhoseColourIsAlpha_IsTheAlphaBandOfTheRaster_WhateverItsName()
    {
        // A 16-bit RGB raster with an alpha band, matched by a generic 4-band profile: libddb names its bands Blue,
        // Green, Red, NIR and gives the last one the colour interpretation Alpha
        var info = new WcsRasterInfo(100, 80, 4, ["Blue", "Green", "Red", "NIR"],
            ColorInterpretations: ["Red", "Green", "Blue", "Alpha"]);

        var bands = WcsCoverageBands.From(info);

        bands.Count.ShouldBe(4, "the render keeps the alpha band of the raster and adds none");
        bands.AppendsAlpha.ShouldBeFalse();
        bands.Names.ShouldBe(["Blue", "Green", "Red", "Alpha"]);
        bands.Resolve(["Alpha"], "RANGESUBSET").ShouldBe([4]);
        Should.Throw<OgcException>(() => bands.Resolve(["NIR"], "RANGESUBSET")).Code.ShouldBe("NoSuchField");
    }

    [Test]
    public void AnAlphaColourOnABandThatIsNotTheLast_IsData_AndTheRenderAddsItsAlpha()
    {
        // The render takes only the last band as the alpha band of the raster; another one is warped as data
        var info = new WcsRasterInfo(100, 80, 4, ["Gray", "Alpha", "Undefined", "Undefined"],
            ColorInterpretations: ["Gray", "Alpha", "Undefined", "Undefined"]);

        var bands = WcsCoverageBands.From(info);

        bands.Count.ShouldBe(5);
        bands.AppendsAlpha.ShouldBeTrue();
    }

    [Test]
    public void NamesAreXmlNames_AndEveryNameIsOneBand()
    {
        var bands = WcsCoverageBands.From(Info(3, "Gray", "gray", "1 st"));

        bands.Names.ShouldBe(["Gray", "gray_2", "_1_st", "alpha"]);
        bands.Names.Distinct(System.StringComparer.OrdinalIgnoreCase).Count().ShouldBe(bands.Count);
    }

    [Test]
    public void ABandNamedAlphaThatIsNotTheLastOne_DoesNotTakeTheNameOfTheAddedBand()
    {
        var bands = WcsCoverageBands.From(Info(2, "alpha", "Red"));

        bands.Names.ShouldBe(["alpha", "Red", "alpha_2"]);
        bands.Resolve(["alpha"], "RANGESUBSET").ShouldBe([1]);
    }

    [TestCase(100, 80, 3, 3, true)]
    [TestCase(100, 80, 3, 1, true)]
    [TestCase(0, 80, 3, 3, false)]
    [TestCase(100, 0, 3, 3, false)]
    [TestCase(100, 80, 0, 0, false)]
    [TestCase(100, 80, 3, 0, false)]
    [TestCase(100, 80, 2, 3, false)]
    public void IsDescribed_NeedsASize_AndABandListThatFitsTheCount(int width, int height, int bandCount, int names,
        bool expected)
    {
        var info = new WcsRasterInfo(width, height, bandCount, [.. Enumerable.Range(1, names).Select(i => $"b{i}")]);

        WcsCoverageBands.IsDescribed(info).ShouldBe(expected);
    }

    [Test]
    public void Resolve_AcceptsNumbersAndNames_InTheOrderAsked()
    {
        var bands = WcsCoverageBands.From(Info(3, "Red", "Green", "Blue"));

        bands.Resolve(["3", "red", "Green"], "RANGESUBSET").ShouldBe([3, 1, 2]);
    }

    [TestCase("0")]
    [TestCase("5")]
    public void Resolve_ANumberOutsideTheBands_IsAnInvalidParameterValue(string token)
    {
        var bands = WcsCoverageBands.From(Info(3, "Red", "Green", "Blue"));

        var ex = Should.Throw<OgcException>(() => bands.Resolve([token], "BANDS"));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Message.ShouldContain("[1,4]", Case.Sensitive, "the alpha band of the coverage is a band");
    }

    [Test]
    public void Resolve_NothingAsked_IsAnInvalidParameterValue()
    {
        var bands = WcsCoverageBands.From(Info(3, "Red", "Green", "Blue"));

        Should.Throw<OgcException>(() => bands.Resolve([" "], "BANDS")).Code.ShouldBe("InvalidParameterValue");
    }

    [Test]
    public void Resolve_OnARasterWhoseBandsAreUnknown_KeepsTheNumbersAsTheyAre()
    {
        var bands = WcsCoverageBands.From(WcsRasterInfo.Empty);

        bands.Count.ShouldBe(0);
        bands.Resolve(["2", "7"], "BANDS").ShouldBe([2, 7]);
        Should.Throw<OgcException>(() => bands.Resolve(["Red"], "BANDS")).Code.ShouldBe("NoSuchField");
    }

    [Test]
    public void TheParsersOfEveryVersion_TakeTheSameNames()
    {
        var bands = WcsCoverageBands.From(Info(3, "Red", "Green", "Blue"));

        WcsRangeSubsetParser.ParseRangeSubset20("Blue,Red", bands).ShouldBe([3, 1]);
        WcsRangeSubsetParser.ParseBands10("Blue,Red", bands).ShouldBe([3, 1]);
        WcsRangeSubsetParser.ParseRangeSubset11("bands[band[Blue,Red]]", bands).ShouldBe([3, 1]);
        WcsRangeSubsetParser.ParseRangeSubset20(null, bands).ShouldBeNull();
        WcsRangeSubsetParser.ParseBands10(" ", bands).ShouldBeNull();
        WcsRangeSubsetParser.ParseRangeSubset11(null, bands).ShouldBeNull();
    }
}
