param()

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot

function Get-SourceCounts {
    param(
        [System.IO.FileInfo[]]$Files,
        [ValidateSet('CSharp', 'Xaml')]
        [string]$Kind
    )

    $physical = 0
    $counted = 0
    foreach ($file in $Files) {
        $inComment = $false
        foreach ($line in [System.IO.File]::ReadAllLines($file.FullName)) {
            $physical++
            $trimmed = $line.Trim()
            if ([string]::IsNullOrWhiteSpace($trimmed)) {
                continue
            }

            if ($Kind -eq 'CSharp') {
                if ($inComment) {
                    if ($trimmed.Contains('*/')) { $inComment = $false }
                    continue
                }

                if ($trimmed.StartsWith('//')) { continue }
                if ($trimmed.StartsWith('/*')) {
                    if (-not $trimmed.Contains('*/')) { $inComment = $true }
                    continue
                }
            }
            else {
                if ($inComment) {
                    if ($trimmed.Contains('-->')) { $inComment = $false }
                    continue
                }

                if ($trimmed.StartsWith('<!--')) {
                    if (-not $trimmed.Contains('-->')) { $inComment = $true }
                    continue
                }
            }

            $counted++
        }
    }

    [pscustomobject]@{
        Files = $Files.Count
        PhysicalLines = $physical
        NonblankNonCommentOnlyLines = $counted
    }
}

$applicationFiles = @(
    Get-ChildItem -LiteralPath (Join-Path $projectRoot 'src') -Recurse -File -Filter '*.cs' |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }
)
$testFiles = @(
    Get-ChildItem -LiteralPath (Join-Path $projectRoot 'tests') -Recurse -File -Filter '*.cs' |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }
)
$xamlFiles = @(
    Get-ChildItem -LiteralPath (Join-Path $projectRoot 'src') -Recurse -File -Filter '*.xaml' |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }
)

$application = Get-SourceCounts -Files $applicationFiles -Kind CSharp
$tests = Get-SourceCounts -Files $testFiles -Kind CSharp
$xaml = Get-SourceCounts -Files $xamlFiles -Kind Xaml

[pscustomobject]@{
    Category = 'Application C#'
    Files = $application.Files
    PhysicalLines = $application.PhysicalLines
    NonblankNonCommentOnlyLines = $application.NonblankNonCommentOnlyLines
}
[pscustomobject]@{
    Category = 'Test C#'
    Files = $tests.Files
    PhysicalLines = $tests.PhysicalLines
    NonblankNonCommentOnlyLines = $tests.NonblankNonCommentOnlyLines
}
[pscustomobject]@{
    Category = 'XAML'
    Files = $xaml.Files
    PhysicalLines = $xaml.PhysicalLines
    NonblankNonCommentOnlyLines = $xaml.NonblankNonCommentOnlyLines
}
[pscustomobject]@{
    Category = 'Total'
    Files = $application.Files + $tests.Files + $xaml.Files
    PhysicalLines = $application.PhysicalLines + $tests.PhysicalLines + $xaml.PhysicalLines
    NonblankNonCommentOnlyLines =
        $application.NonblankNonCommentOnlyLines + $tests.NonblankNonCommentOnlyLines + $xaml.NonblankNonCommentOnlyLines
} | Format-Table -AutoSize

Write-Output 'Comment-only lines are excluded by line-prefix/block-comment state checks; inline comments remain counted.'
Write-Output 'This is a reproducible line-based metric, not a compiler/parser-aware LOC count.'
