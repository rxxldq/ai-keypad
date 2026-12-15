using System.Runtime.CompilerServices;

namespace AiKeypad.Tests;

// Every test assembly run starts in Chinese whatever the machine language is; tests that switch the language restore it.
internal static class LanguageSetup
{
    [ModuleInitializer] internal static void Init() => Loc.Choose(UiLanguage.Chinese, "zh-CN");
}
