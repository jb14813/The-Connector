param(
    [switch]$IncludeTests
)

function Get-CommentStats {
    param(
        [Parameter(Mandatory = $true)]
        [string]$RootPath,
        [string[]]$ExcludePathPatterns = @(),
        [string[]]$ExcludeNamePatterns = @()
    )

    $files = Get-ChildItem -Path $RootPath -Recurse -File -Filter *.cs | Where-Object {
        foreach ($pattern in $ExcludePathPatterns) {
            if ($_.FullName -match $pattern) { return $false }
        }
        foreach ($namePattern in $ExcludeNamePatterns) {
            if ($_.Name -like $namePattern) { return $false }
        }
        return $true
    }

    $rows = foreach ($file in $files) {
        $lines = Get-Content -Path $file.FullName
        $nonEmpty = 0
        $comment = 0
        $xml = 0

        foreach ($line in $lines) {
            $trim = $line.Trim()
            if ($trim.Length -gt 0) { $nonEmpty++ }

            if ($trim.StartsWith('///')) {
                $comment++
                $xml++
                continue
            }

            if ($trim.StartsWith('//') -or
                $trim.StartsWith('/*') -or
                $trim.StartsWith('*') -or
                $trim.StartsWith('*/')) {
                $comment++
            }
        }

        [pscustomobject]@{
            File = $file.FullName
            NonEmptyLines = $nonEmpty
            CommentLines = $comment
            XmlCommentLines = $xml
            HasComments = $comment -gt 0
            CommentPct = if ($nonEmpty -gt 0) { [math]::Round(($comment / $nonEmpty) * 100, 2) } else { 0 }
        }
    }

    return $rows
}

function Write-Section {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Name,
        [Parameter(Mandatory = $true)]
        [object[]]$Rows,
        [Parameter(Mandatory = $true)]
        [string]$WorkspaceRoot
    )

    $filesWithComments = ($Rows | Where-Object { $_.HasComments }).Count
    $filesWithoutComments = ($Rows | Where-Object { -not $_.HasComments }).Count
    $nonEmpty = ($Rows | Measure-Object -Property NonEmptyLines -Sum).Sum
    $commentLines = ($Rows | Measure-Object -Property CommentLines -Sum).Sum
    $xmlCommentLines = ($Rows | Measure-Object -Property XmlCommentLines -Sum).Sum

    "$Name summary:"
    [pscustomobject]@{
        Files = $Rows.Count
        FilesWithComments = $filesWithComments
        FilesWithoutComments = $filesWithoutComments
        FileCoveragePct = if ($Rows.Count -gt 0) { [math]::Round(($filesWithComments / $Rows.Count) * 100, 2) } else { 0 }
        NonEmptyLines = $nonEmpty
        CommentLines = $commentLines
        XmlCommentLines = $xmlCommentLines
        LineCoveragePct = if ($nonEmpty -gt 0) { [math]::Round(($commentLines / $nonEmpty) * 100, 2) } else { 0 }
    } | Format-List

    ""
    "$Name files without comments (top 15 by size):"
    $Rows |
        Where-Object { -not $_.HasComments } |
        Sort-Object @{ Expression = 'NonEmptyLines'; Descending = $true } |
        Select-Object -First 15 @{
            Name = 'File'
            Expression = { $_.File.Substring($WorkspaceRoot.Length + 1) }
        }, NonEmptyLines |
        Format-Table -AutoSize

    ""
    "$Name files by lowest comment density (min 40 non-empty lines):"
    $Rows |
        Where-Object { $_.NonEmptyLines -ge 40 } |
        Sort-Object CommentPct, @{ Expression = 'NonEmptyLines'; Descending = $true } |
        Select-Object -First 15 @{
            Name = 'File'
            Expression = { $_.File.Substring($WorkspaceRoot.Length + 1) }
        }, NonEmptyLines, CommentLines, XmlCommentLines, CommentPct |
        Format-Table -AutoSize

    ""
}

$workspaceRoot = (Get-Location).Path
$prodRows = Get-CommentStats -RootPath (Join-Path $workspaceRoot 'TheConnectorApp') `
    -ExcludePathPatterns @('\\obj\\', '\\bin\\') `
    -ExcludeNamePatterns @('*.Designer.cs', '*.g.cs', '*.AssemblyInfo.cs', '*.GlobalUsings.g.cs')

Write-Section -Name 'Production' -Rows $prodRows -WorkspaceRoot $workspaceRoot

if ($IncludeTests) {
    $testRows = Get-CommentStats -RootPath (Join-Path $workspaceRoot 'TheConnectorApp.Tests') `
        -ExcludePathPatterns @('\\obj\\', '\\bin\\') `
        -ExcludeNamePatterns @('*.Designer.cs', '*.g.cs', '*.AssemblyInfo.cs', '*.GlobalUsings.g.cs')

    Write-Section -Name 'Tests' -Rows $testRows -WorkspaceRoot $workspaceRoot
}
