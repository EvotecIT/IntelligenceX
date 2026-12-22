# One-command local startup of IX Desktop with the chat service and the tool packs beside it.

[CmdletBinding()] param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',
    [switch] $NoBuild,
    [switch] $IncludePrivateToolPacks,
    [string] $TestimoXRoot,
    [switch] $BuildOnly
)

& (Join-Path $PSScriptRoot 'Run-ChatApp.ps1') @PSBoundParameters -App Desktop -AppArguments '--open'
