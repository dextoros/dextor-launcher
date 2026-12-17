using System.Globalization;
using FluentAssertions;
using Xunit;

using DexTor.Application;

namespace DexTor.Application.Tests;

public class LocalizationTests
{
    [Theory]
    [InlineData("en", "Developer signature and SHA-256 checksum")]
    [InlineData("ru", "Подпись разработчика и контрольная сумма SHA-256")]
    [InlineData("nl-NL", "Developer signature and SHA-256 checksum")]
    public void GlassOverviewTextIsLocalizedWithEnglishFallback(string language, string expected)
    {
        new Localizer(language).T("launcher.wizard.intro.detail_image").Should().Be(expected);
    }

    [Fact]
    public void LocalizerUsesCurrentCultureLanguageWhenSupported()
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("ru-RU");
        try
        {
            var localizer = new Localizer();
            localizer.T("launcher.warning").Should().Be("Проверка среды завершена с предупреждениями.");
            localizer.TryGetLanguage(out var language).Should().BeTrue();
            language.Should().Be("ru");
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [Fact]
    public void LocalizerFallsBackToEnglishForUnsupportedCulture()
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("nl-NL");
        try
        {
            var localizer = new Localizer();
            localizer.T("launcher.warning").Should().Be("Environment check completed with warnings.");
            localizer.TryGetLanguage(out var language).Should().BeFalse();
            language.Should().Be("en");
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [Fact]
    public void MissingKeyFallsBackToEnglish()
    {
        var localizer = new Localizer();
        var text = localizer.T("does.not.exist");
        text.Should().Be("does.not.exist");
    }

    [Fact]
    public void UnsupportedLocaleFallsBackToEnglish()
    {
        LocaleCatalog.GetSupportedLanguage("zz-ZZ").Should().Be(Localizer.DefaultLanguage);
    }

    // The table agreed with DexTor OS: sixteen languages, everything else is English.
    [Theory]
    [InlineData("en-US", "en")]
    [InlineData("en-GB", "en")]
    [InlineData("ru-RU", "ru")]
    [InlineData("uk-UA", "uk")]
    [InlineData("de-DE", "de")]
    [InlineData("de-AT", "de")]
    [InlineData("es-ES", "es")]
    [InlineData("es-MX", "es")]
    [InlineData("fr-FR", "fr")]
    [InlineData("fr-CA", "fr")]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("pt-PT", "pt-BR")]
    [InlineData("pl-PL", "pl")]
    [InlineData("tr-TR", "tr")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh-SG", "zh-CN")]
    [InlineData("zh-Hans", "zh-CN")]
    [InlineData("zh-Hans-CN", "zh-CN")]
    [InlineData("zh-Hans-SG", "zh-CN")]
    [InlineData("zh", "zh-CN")]
    [InlineData("zh-Hant", "en")]
    [InlineData("zh-Hant-TW", "en")]
    [InlineData("zh-TW", "en")]
    [InlineData("zh-HK", "en")]
    [InlineData("zh-MO", "en")]
    [InlineData("ja-JP", "ja")]
    [InlineData("id-ID", "id")]
    [InlineData("it-IT", "it")]
    [InlineData("it-CH", "it")]
    [InlineData("vi-VN", "vi")]
    [InlineData("hi-IN", "hi")]
    [InlineData("nl-NL", "en")]
    [InlineData("sv-SE", "en")]
    [InlineData("ko-KR", "ko")]
    [InlineData("", "en")]
    public void TheWindowsLanguageMapsToOneOfTheSixteenOrEnglish(string windowsLanguage, string expected)
    {
        LocaleCatalog.GetSupportedLanguage(windowsLanguage).Should().Be(expected);
    }

    [Fact]
    public void TraditionalChineseWindowsStartsInEnglish()
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("zh-TW");
        try
        {
            Localizer.ResolveLanguage().Should().Be("en");
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    // "34%" in every language: no space, no no-break space, no leading sign.
    [Fact]
    public void PercentIsWrittenWithoutASpaceInEveryLanguage()
    {
        var args = new Dictionary<string, string> { ["percent"] = "34" };
        foreach (var language in LocaleCatalog.SupportedLanguages)
        {
            var localizer = new Localizer(language);
            foreach (var key in LocaleCatalog.GetLocalizationKeys(language))
            {
                var template = localizer.T(key);
                if (!template.Contains("{percent}", StringComparison.Ordinal)) continue;

                var shown = localizer.T(key, args);
                shown.Should().Contain("34%", $"{language} / {key}");
                shown.Should().NotContain("%34", $"{language} / {key}");
            }
        }
    }

    [Fact]
    public void NoTranslationPutsASpaceBeforeThePercentSign()
    {
        foreach (var language in LocaleCatalog.SupportedLanguages)
        {
            var localizer = new Localizer(language);
            foreach (var key in LocaleCatalog.GetLocalizationKeys(language))
            {
                var text = localizer.T(key);
                for (var at = text.IndexOf('%'); at >= 0; at = text.IndexOf('%', at + 1))
                {
                    var spaced = at >= 2
                        && char.IsWhiteSpace(text[at - 1])
                        && (char.IsDigit(text[at - 2]) || text[at - 2] == '}');
                    spaced.Should().BeFalse($"{language} / {key}: \"{text}\"");
                }
            }
        }
    }

    [Fact]
    public void SupportedLocaleRuReturnsRussian()
    {
        var culture = new CultureInfo("ru-RU");
        LocaleCatalog.GetSupportedLanguage(culture.Name).Should().Be("ru");
    }
}
