using System.Drawing;

using FluentAssertions;

using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// The wizard's look as shown in the README screenshots. Change these values only together
/// with an approved design change, never just to make a merge pass.
/// </summary>
public sealed class ApprovedDesignTests
{
    [Fact]
    public void TextKeepsTheApprovedColours()
    {
        WizardDesign.Text.Should().Be(Color.FromArgb(0xF2, 0xF2, 0xF5));
        WizardDesign.TextSecondary.Should().Be(Color.FromArgb(0xA6, 0xA6, 0xBC));
        WizardDesign.TextDisabled.Should().Be(Color.FromArgb(0x6A, 0x6A, 0x7A));
    }

    [Fact]
    public void ThePrimaryButtonIsADarkFaceWithAGreenOutline()
    {
        WizardDesign.GoFace.Should().Be(Color.FromArgb(0x12, 0x14, 0x1A));
        WizardDesign.Green.Should().Be(Color.FromArgb(0x3D, 0xDC, 0x97));
    }

    [Fact]
    public void WarningAndErrorKeepTheApprovedColours()
    {
        WizardDesign.Warning.Should().Be(Color.FromArgb(0xF2, 0x8C, 0x28));
        WizardDesign.WarningText.Should().Be(Color.FromArgb(0xF5, 0xA0, 0x4A));
        WizardDesign.Error.Should().Be(Color.FromArgb(0xE0, 0x64, 0x64));
    }

    [Fact]
    public void TheStepperUsesNoStepperMarksOrMonoFont()
    {
        // The stepper draws its own discs and the wizard uses Inter only: no separate
        // StepperMarks class and no embedded Geist Mono font.
        typeof(WizardDesign).Assembly.GetType("DexTor.Launcher.StepperMarks").Should().BeNull();
        typeof(WizardDesign).Assembly.GetManifestResourceNames()
            .Should().NotContain(name => name.Contains("GeistMono"));
    }
}
