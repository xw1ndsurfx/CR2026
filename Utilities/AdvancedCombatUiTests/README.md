# Advanced combat UI validation

Run from the repository root:

```powershell
dotnet run --project Utilities/AdvancedCombatUiTests/AdvancedCombatUiTests.csproj -c Release
```

The harness renders the production Gwen `AdvancedCombatHud` using the repository's GDI+ test renderer. It checks that the HUD stays on screen and above a supplied action bar, and that its labels remain inside the panel. It writes 36 PNG previews to `validation-local/advanced-combat-ui`: parry, exhaustion, boss combo and spell warning in EN/FR/ES at 800×600, 1280×720 and 1920×1080.

Fixtures supply explicit server-state packets. The input system is absent, so tutorial key captions show `-`; `AdvancedCombatHudTests` separately verifies custom key captions in all three languages. These previews do not validate GPU rendering, live combat, window visibility rules or audible playback.

For the native combat tests, shared rules, client tests, application builds and packaged WAV checks, run `scripts/Verify-AdvancedCombat.ps1` on Windows with .NET 8 and Python 3 installed.
