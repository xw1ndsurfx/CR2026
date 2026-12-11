param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
Push-Location ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')))
try {
    & dotnet build Intersect.Network/Intersect.Network.csproj -c $Configuration -m:1 -p:RunAnalyzers=false
    if ($LASTEXITCODE -ne 0) { throw 'Network build failed.' }
    $combatPublicKey = [IO.Path]::GetFullPath("Intersect.Network/bin/$Configuration/keys/network.handshake.bkey.pub")
    $combatPrivateKey = [IO.Path]::GetFullPath("Intersect.Network/bin/$Configuration/keys/network.handshake.bkey")
    $combatKeys = @("-p:NetworkHandshakePublicKey=$combatPublicKey", "-p:NetworkHandshakePrivateKey=$combatPrivateKey")
    & dotnet test Intersect.Tests/Intersect.Tests.csproj -c $Configuration -m:1 -p:RunAnalyzers=false @combatKeys --filter 'FullyQualifiedName~AdvancedCombat|FullyQualifiedName~AdvancedBossCombo|FullyQualifiedName~AdvancedPlayerCombo|FullyQualifiedName~AdvancedSpellTelegraph|FullyQualifiedName~TutorialCombatLessons|FullyQualifiedName~TutorialTests'
    if ($LASTEXITCODE -ne 0) { throw 'Combat rules or tutorial tests failed.' }
    & dotnet test Intersect.Tests.Server/Intersect.Tests.Server.csproj -c $Configuration -m:1 -p:RunAnalyzers=false @combatKeys --filter 'FullyQualifiedName~AdvancedCombat'
    if ($LASTEXITCODE -ne 0) { throw 'Native combat tests failed.' }
    & dotnet test Intersect.Tests.Client/Intersect.Tests.Client.csproj -c $Configuration -m:1 -p:RunAnalyzers=false @combatKeys --filter 'FullyQualifiedName~AdvancedCombat|FullyQualifiedName~WeaponSkillHud|FullyQualifiedName~FishingAudio'
    if ($LASTEXITCODE -ne 0) { throw 'Combat client tests failed.' }
    & dotnet run --project Utilities/AdvancedCombatUiTests/AdvancedCombatUiTests.csproj -c $Configuration -p:RunAnalyzers=false @combatKeys
    if ($LASTEXITCODE -ne 0) { throw 'Combat UI rendering checks failed.' }
    $assetArguments = @('scripts/advanced-combat/verify_assets.py')
    foreach ($project in @('Intersect.Client/Intersect.Client.csproj','Intersect.Editor/Intersect.Editor.csproj')) {
        & dotnet build $project -c $Configuration -m:1 -p:RunAnalyzers=false @combatKeys
        if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
        $target = & dotnet msbuild $project -nologo "-p:Configuration=$Configuration" -getProperty:TargetDir
        if ($LASTEXITCODE -ne 0) { throw "Cannot resolve output: $project" }
        $assetArguments += @('--output', ($target -join [Environment]::NewLine).Trim())
    }
    & python @assetArguments
    if ($LASTEXITCODE -ne 0) { throw 'Combat sound verification failed.' }
}
finally { Pop-Location }
