# Resolves and validates the D365FO test configuration for repository PowerShell test scripts.
# Never falls back to the active Visual Studio/registry configuration, which may point at a real project's repository.

function Resolve-XppTestConfig {
    param(
        [Parameter(Position = 0)]
        [string]$ExplicitConfig = ''
    )

    $defaultConfigName = 'XvsDemo___10.0.2790.108.json'
    $localAppData = if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { '' }
    $xppConfigDir = [IO.Path]::Combine($localAppData, 'Microsoft', 'Dynamics365', 'XPPConfig')
    $expectedPath = [IO.Path]::Combine($xppConfigDir, $defaultConfigName)

    $raw = if ($ExplicitConfig -and $ExplicitConfig.Trim()) {
        $ExplicitConfig.Trim()
    } elseif ($env:XPP_TEST_CONFIG -and $env:XPP_TEST_CONFIG.Trim()) {
        $env:XPP_TEST_CONFIG.Trim()
    } else {
        $expectedPath
    }

    $configPath = $raw
    if (-not (Test-Path -LiteralPath $configPath) -and ([IO.Path]::GetFileName($raw) -eq $raw)) {
        $inXppConfig = [IO.Path]::Combine($xppConfigDir, $raw)
        if (Test-Path -LiteralPath $inXppConfig) {
            $configPath = $inXppConfig
        }
    }
    $configPath = [IO.Path]::GetFullPath($configPath)

    $prefix = 'FATAL: Refusing to run test script against a non-test or client configuration.'
    $hint = "Set XPP_TEST_CONFIG to the isolated test configuration ($expectedPath)."

    if (-not (Test-Path -LiteralPath $configPath)) {
        throw "$prefix`n  Reason: Configuration file not found: $configPath`n  $hint"
    }

    try {
        $content = [IO.File]::ReadAllText($configPath, [Text.Encoding]::UTF8).TrimStart([char]0xFEFF)
        $parsed = $content | ConvertFrom-Json
    } catch {
        throw "$prefix`n  Reason: Invalid JSON in configuration file ${configPath}: $($_.Exception.Message)`n  $hint"
    }

    $rawStore = if ($null -ne $parsed -and $parsed.ModelStoreFolder) { ([string]$parsed.ModelStoreFolder).Trim() } else { '' }
    $modelStoreFolder = $rawStore.TrimEnd('\', '/')
    if (-not $modelStoreFolder) {
        throw "$prefix`n  Reason: $configPath does not define a valid ModelStoreFolder.`n  $hint"
    }

    $leaf = [IO.Path]::GetFileName($modelStoreFolder)
    if ($env:XPP_ALLOW_CUSTOM_TEST_STORE -ne '1' -and -not $leaf.ToLowerInvariant().StartsWith('customxppmetadata')) {
        throw "$prefix`n  Reason: $configPath points ModelStoreFolder to '$modelStoreFolder' (basename '$leaf' does not start with 'CustomXppMetadata').`n  $hint"
    }

    $descriptorPath = [IO.Path]::Combine($modelStoreFolder, 'testcust', 'Descriptor', 'testcust.xml')
    if (-not (Test-Path -LiteralPath $descriptorPath)) {
        throw "$prefix`n  Reason: $configPath has ModelStoreFolder '$modelStoreFolder', which does not contain test model descriptor '$descriptorPath'.`n  $hint"
    }

    return $configPath
}
