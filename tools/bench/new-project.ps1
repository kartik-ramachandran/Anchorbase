<#
.SYNOPSIS
  Makes the benchmark's project and table, and writes its id and owner key to data/bench/project.json.
#>
param(
    [string]$Url = 'http://localhost:5310',
    [string]$AdminKey = 'dev-admin-key',
    [string]$Out = (Join-Path $PSScriptRoot '..' '..' 'data' 'bench' 'project.json')
)
$ErrorActionPreference = 'Stop'
function Call([string]$Path, [string]$Key, $Body) {
    Invoke-RestMethod -Method Post -Uri "$Url$Path" -Headers @{ Authorization = "Bearer $Key" } -ContentType 'application/json' -Body ($Body | ConvertTo-Json -Depth 10)
}

$made = Call '/v1/projects' $AdminKey @{ name = 'Benchmark' }
$id = $made.project.id
$key = $made.ownerKey.secret
Call "/v1/projects/$id/collections" $key @{
    name   = 'listings'
    fields = @(
        @{ name = 'address'; type = 'string'; required = $true }
        @{ name = 'suburb'; type = 'string'; required = $true }
        @{ name = 'price'; type = 'integer' }
        @{ name = 'bedrooms'; type = 'integer' }
        @{ name = 'status'; type = 'string'; values = @('active', 'sold', 'withdrawn') }
        @{ name = 'listed_on'; type = 'date' }
    )
} | Out-Null
Call "/v1/projects/$id/collections/listings/indexes" $key @{ fields = @('suburb', 'bedrooms') } | Out-Null

New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
@{ projectId = $id; ownerKey = $key } | ConvertTo-Json | Set-Content $Out
Write-Host $id
