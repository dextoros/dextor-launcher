using DexTor.Contracts;
using FluentAssertions;
using Xunit;

namespace DexTor.Contracts.Tests;

public sealed class ImageFileNameTests
{
    [Theory]
    [InlineData("DextorOS_1_1_49.iso")]
    [InlineData("DextorOS_1_1_49.ISO")]
    [InlineData("dextor-os-1.1.49.iso")]
    [InlineData("latest.iso")]
    [InlineData("a.iso")]
    public void APlainIsoNameIsAccepted(string name)
    {
        ImageFileName.IsAcceptable(name).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".iso")]
    [InlineData("DextorOS_1_1_49")]
    [InlineData("DextorOS_1_1_49.img")]
    [InlineData("DextorOS_1_1_49.iso.exe")]
    [InlineData("setup.exe")]
    [InlineData("DextorOS 1.iso")]
    [InlineData("DextorOS_1_1_49.iso ")]
    [InlineData("DextorOS_1_1_49.iso.")]
    [InlineData("../DextorOS.iso")]
    [InlineData(@"..\DextorOS.iso")]
    [InlineData("folder/DextorOS.iso")]
    [InlineData(@"folder\DextorOS.iso")]
    [InlineData("a..iso")]
    [InlineData("..iso")]
    [InlineData(".hidden.iso")]
    [InlineData("-option.iso")]
    [InlineData("C:DextorOS.iso")]
    [InlineData("DextorOS.iso:stream.iso")]
    [InlineData("a%2Fb.iso")]
    [InlineData("a%5Cb.iso")]
    [InlineData("a*b.iso")]
    [InlineData("a?b.iso")]
    [InlineData("a\"b.iso")]
    [InlineData("a<b>.iso")]
    [InlineData("a|b.iso")]
    [InlineData("a\tb.iso")]
    [InlineData("a\0b.iso")]
    [InlineData("imäge.iso")]
    [InlineData("NUL.iso")]
    [InlineData("nul.iso")]
    [InlineData("CON.iso")]
    [InlineData("AUX.iso")]
    [InlineData("PRN.iso")]
    [InlineData("COM1.iso")]
    [InlineData("com9.backup.iso")]
    [InlineData("LPT1.iso")]
    [InlineData("CONIN$.iso")]
    public void AnythingElseIsRefused(string? name)
    {
        ImageFileName.IsAcceptable(name).Should().BeFalse();
    }

    [Fact]
    public void ANameIsNoLongerThanTheLimit()
    {
        var longest = new string('a', ImageFileName.MaxLength - ImageFileName.Extension.Length) + ImageFileName.Extension;

        ImageFileName.IsAcceptable(longest).Should().BeTrue();
        ImageFileName.IsAcceptable("a" + longest).Should().BeFalse();
    }

    [Theory]
    [InlineData("DextorOS_1_1_49.iso")]
    [InlineData("latest.iso")]
    public void AnAcceptedNameStaysInsideTheCacheFolder(string name)
    {
        var cache = Path.Combine(Path.GetTempPath(), "DexTor", "cache");

        Path.GetDirectoryName(Path.GetFullPath(Path.Combine(cache, name))).Should().Be(cache);
        Path.GetFileName(name).Should().Be(name);
    }
}

public sealed class ImageVersionTests
{
    [Theory]
    [InlineData("DextorOS_1_1_49.iso", "1.1.49")]
    [InlineData("DextorOS_1_1_29.ISO", "1.1.29")]
    [InlineData("DextorOS_2_0.iso", "2.0")]
    [InlineData("DextorOS_1_1_49_2.iso", "1.1.49.2")]
    [InlineData("dextor-os-1.1.49.iso", "1.1.49")]
    [InlineData("DextorOS_01_001_049.iso", "1.1.49")]
    public void TheVersionIsReadFromTheEndOfTheName(string fileName, string expected)
    {
        ImageVersion.TryParseFromFileName(fileName)!.ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData("latest.iso")]
    [InlineData("DextorOS.iso")]
    [InlineData("DextorOS_49.iso")]
    [InlineData("DextorOS_1_2_3_4_5.iso")]
    [InlineData("DextorOS_1__49.iso")]
    [InlineData("DextorOS_1_1_49.img")]
    [InlineData("DextorOS_1_1_49")]
    [InlineData("DextorOS_1_1_4900000.iso")]
    [InlineData("DextorOS_1_1_49-beta.iso")]
    [InlineData("")]
    [InlineData(null)]
    public void ANameWithoutAVersionGivesNone(string? fileName)
    {
        ImageVersion.TryParseFromFileName(fileName).Should().BeNull();
    }

    [Theory]
    [InlineData("1.1.48", "1.1.49")]
    [InlineData("1.1.9", "1.1.10")]
    [InlineData("1.1.49", "1.2.0")]
    [InlineData("1.9.99", "2.0.0")]
    [InlineData("1.1", "1.1.1")]
    [InlineData("1.1.49", "1.1.49.1")]
    public void VersionsAreOrderedByNumberPartByPart(string lower, string higher)
    {
        var low = ImageVersion.TryParse(lower)!;
        var high = ImageVersion.TryParse(higher)!;

        (low < high).Should().BeTrue();
        (high > low).Should().BeTrue();
        (low >= high).Should().BeFalse();
        (high <= low).Should().BeFalse();
        low.CompareTo(high).Should().BeNegative();
        low.Equals(high).Should().BeFalse();
    }

    [Fact]
    public void TrailingZerosDoNotMakeADifferentVersion()
    {
        var shorter = ImageVersion.TryParse("1.1")!;
        var longer = ImageVersion.TryParse("1_1_0")!;

        (shorter == longer).Should().BeTrue();
        (shorter != longer).Should().BeFalse();
        shorter.GetHashCode().Should().Be(longer.GetHashCode());
        (shorter >= longer && shorter <= longer).Should().BeTrue();
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1.")]
    [InlineData(".1")]
    [InlineData("1.x")]
    [InlineData("1.-1")]
    [InlineData("1. 1")]
    [InlineData("+1.1")]
    [InlineData("1.1.1.1.1")]
    [InlineData("1.12345678")]
    public void WhatIsNotAVersionIsNotParsed(string text)
    {
        ImageVersion.TryParse(text).Should().BeNull();
    }
}
