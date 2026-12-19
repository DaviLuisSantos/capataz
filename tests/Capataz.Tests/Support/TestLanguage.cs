using System.Runtime.CompilerServices;
using Capataz.Client.I18n;

namespace Capataz.Tests.Support;

/// <summary>The text assertions are written in English, whatever the language of the machine running them.</summary>
internal static class TestLanguage
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Also inherited by the processes the tests start.
        Environment.SetEnvironmentVariable("CAPATAZ_LANG", "en");
        Texts.Use("en");
    }
}
