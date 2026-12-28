Import-Module "PSPublishModule" -Force

Build-Module -ModuleName 'IntelligenceX' {
    $convertToBuildBoolean = {
        param([string] $Value, [bool] $Default)

        if ([string]::IsNullOrWhiteSpace($Value)) {
            return $Default
        }

        switch ($Value.Trim().ToLowerInvariant()) {
            { $_ -in '1', 'true', 'yes', 'on' } { return $true }
            { $_ -in '0', 'false', 'no', 'off' } { return $false }
            default { throw "Unsupported boolean value '$Value'. Use true/false, 1/0, yes/no, or on/off." }
        }
    }

    # Usual defaults as per standard module
    $Manifest = [ordered] @{
        ModuleVersion        = '0.1.1'
        CompatiblePSEditions = @('Desktop', 'Core')
        GUID                 = '8fc3e038-c57b-44f3-bc7f-714beb3bd65a'
        Author               = 'Przemyslaw Klys'
        CompanyName          = 'Evotec'
        Copyright            = "(c) 2011 - $((Get-Date).Year) Przemyslaw Klys @ Evotec. All rights reserved."
        Description          = 'IntelligenceX is a PowerShell module for the Codex app-server client.'
        Tags                 = @('Windows', 'MacOS', 'Linux')
        IconUri              = 'https://raw.githubusercontent.com/EvotecIT/IntelligenceX/master/Assets/Icons/IntelligenceX_128x128.png'
        ProjectUri           = 'https://github.com/EvotecIT/IntelligenceX'
        PowerShellVersion    = '5.1'
        # FormatsToProcess     = @('IntelligenceX.Format.ps1xml')
    }
    New-ConfigurationManifest @Manifest

    $ConfigurationFormat = [ordered] @{
        RemoveComments                              = $false

        PlaceOpenBraceEnable                        = $true
        PlaceOpenBraceOnSameLine                    = $true
        PlaceOpenBraceNewLineAfter                  = $true
        PlaceOpenBraceIgnoreOneLineBlock            = $false

        PlaceCloseBraceEnable                       = $true
        PlaceCloseBraceNewLineAfter                 = $false
        PlaceCloseBraceIgnoreOneLineBlock           = $false
        PlaceCloseBraceNoEmptyLineBefore            = $true

        UseConsistentIndentationEnable              = $true
        UseConsistentIndentationKind                = 'space'
        UseConsistentIndentationPipelineIndentation = 'IncreaseIndentationAfterEveryPipeline'
        UseConsistentIndentationIndentationSize     = 4

        UseConsistentWhitespaceEnable               = $true
        UseConsistentWhitespaceCheckInnerBrace      = $true
        UseConsistentWhitespaceCheckOpenBrace       = $true
        UseConsistentWhitespaceCheckOpenParen       = $true
        UseConsistentWhitespaceCheckOperator        = $true
        UseConsistentWhitespaceCheckPipe            = $true
        UseConsistentWhitespaceCheckSeparator       = $true

        AlignAssignmentStatementEnable              = $true
        AlignAssignmentStatementCheckHashtable      = $true

        UseCorrectCasingEnable                      = $true
    }
    # format PSD1 and PSM1 files when merging into a single file
    # enable formatting is not required as Configuration is provided
    New-ConfigurationFormat -ApplyTo 'OnMergePSM1', 'OnMergePSD1' -Sort None @ConfigurationFormat
    # format PSD1 and PSM1 files within the module
    # enable formatting is required to make sure that formatting is applied (with default settings)
    New-ConfigurationFormat -ApplyTo 'DefaultPSD1', 'DefaultPSM1' -EnableFormatting -Sort None
    # when creating PSD1 use special style without comments and with only required parameters
    New-ConfigurationFormat -ApplyTo 'DefaultPSD1', 'OnMergePSD1' -PSD1Style 'Minimal'

    # configuration for documentation, at the same time it enables documentation processing
    New-ConfigurationDocumentation -Enable -PathReadme 'Docs\Readme.md' -Path 'Docs' -SyncExternalHelpToProjectRoot

    New-ConfigurationImportModule -ImportSelf -ImportRequiredModules

    $newConfigurationBuildSplat = @{
        Enable                            = $true
        SignModule                        = & $convertToBuildBoolean $Env:SignModule $false
        MergeModuleOnBuild                = $true
        MergeFunctionsFromApprovedModules = $true
        CertificateThumbprint             = '483292C9E317AA13B07BB7A96AE9D1A5ED9E7703'
        NETProjectPath                    = "$PSScriptRoot\..\..\IntelligenceX.PowerShell"
        ResolveBinaryConflicts            = $true
        ResolveBinaryConflictsName        = 'IntelligenceX.PowerShell'
        NETProjectName                    = 'IntelligenceX.PowerShell'
        NETBinaryModule                   = 'IntelligenceX.PowerShell.dll'
        NETConfiguration                  = 'Release'
        NETFramework                      = 'net472', 'net10.0'
        DotSourceLibraries                = $true
        NETSearchClass                    = 'IntelligenceX.PowerShell.CmdletConnectIntelligenceX'
        NETBinaryModuleDocumentation      = $true
        RefreshPSD1Only                   = & $convertToBuildBoolean $Env:RefreshPSD1Only $false
    }

    New-ConfigurationBuild @newConfigurationBuildSplat

    # Copy formatting file to module output
    #New-ConfigurationModule -Type RequiredFile -Path "$PSScriptRoot\..\..\IntelligenceX.PowerShell\IntelligenceX.Format.ps1xml" -Destination 'IntelligenceX.Format.ps1xml'

    New-ConfigurationArtefact -Type Unpacked -Enable -Path "$PSScriptRoot\..\Artefacts\Unpacked" -RequiredModulesPath "$PSScriptRoot\..\Artefacts\Unpacked\Modules"
    New-ConfigurationArtefact -Type Packed -Enable -Path "$PSScriptRoot\..\Artefacts\Packed" -IncludeTagName -ArtefactName "IntelligenceX-PowerShellModule.<TagModuleVersionWithPreRelease>.zip" -ID 'ToGitHub'

    # global options for publishing to github/psgallery
    #New-ConfigurationPublish -Type PowerShellGallery -FilePath 'C:\Support\Important\PowerShellGalleryAPI.txt' -Enabled:$true
    #New-ConfigurationPublish -Type GitHub -FilePath 'C:\Support\Important\GitHubAPI.txt' -UserName 'EvotecIT' -Enabled:$true -ID 'ToGitHub' -OverwriteTagName 'IntelligenceX-PowerShellModule.<TagModuleVersionWithPreRelease>'
}
