<#
.SYNOPSIS
  Fills a project with realistic billing data: customers, invoices, payments and credit reviews, through the normal
  API (so every row is checked, audited, copied into silver, counted in gold tables and, for invoice notes, embedded
  for search).

.EXAMPLE
  ./scripts/seed-billing.ps1 -Email owner@anchorbase.test -Password '...'
  ./scripts/seed-billing.ps1 -Customers 5000 -Project 'Billing EU'
  ./scripts/seed-billing.ps1 -FromTestAccounts      # local development: signs in with data/test-accounts.txt
#>
param(
    [string]$Url = 'http://localhost:5310',
    [string]$Email = 'owner@anchorbase.test',
    [string]$Password,
    [string]$Project = 'Billing demo',
    [int]$Customers = 1000,
    [int]$Seed = 42,
    [switch]$FromTestAccounts
)

$ErrorActionPreference = 'Stop'
$Url = $Url.TrimEnd('/')
$studio = @{ 'X-Anchorbase-Studio' = '1' }

if ($FromTestAccounts -and -not $Password) {
    $file = Join-Path $PSScriptRoot '..' 'data' 'test-accounts.txt'
    $line = Get-Content $file | Where-Object { $_ -match '^Password' } | Select-Object -First 1
    if (-not $line) { throw "No password line in $file." }
    $Password = ($line -split ':', 2)[1].Trim()
}
if (-not $Password) { $Password = Read-Host -MaskInput "Password for $Email" }

function Call([string]$Method, [string]$Path, $Body) {
    $req = @{ Method = $Method; Uri = "$Url$Path"; WebSession = $script:web; Headers = $studio }
    if ($null -ne $Body) { $req.ContentType = 'application/json'; $req.Body = ($Body | ConvertTo-Json -Depth 20 -Compress) }
    Invoke-RestMethod @req
}

# ---------------------------------------------------------------- Sign in, find the project
$script:web = $null
Invoke-RestMethod -Method Post -Uri "$Url/auth/login" -Headers $studio -ContentType 'application/json' `
    -Body (@{ email = $Email; password = $Password } | ConvertTo-Json) -SessionVariable web | Out-Null
$script:web = $web
$me = Call GET '/auth/me'
$org = $me.organizations | Select-Object -First 1
Write-Host "Signed in as $($me.user.name) in $($org.name)."

$projects = Call GET "/v1/orgs/$($org.id)/projects"
$p = $projects | Where-Object { $_.name -eq $Project } | Select-Object -First 1
if (-not $p) {
    $p = Call POST "/v1/orgs/$($org.id)/projects" @{ name = $Project }
    Write-Host "Created project $Project."
}
$pid_ = $p.id
$base = "/v1/projects/$pid_"

# ---------------------------------------------------------------- Tables, silver, the vector field
$tables = Call GET "$base/collections"
if (-not ($tables | Where-Object { $_.name -eq 'customers' })) {
    $installed = Call POST "$base/packs/billing/install"
    Write-Host "Installed the billing pack: $($installed.created -join ', '); gold tables: $($installed.gold -join ', ')."
}
try {
    $silver = Call GET "$base/silver"
    if (-not $silver.enabled) { Call POST "$base/silver/enable" | Out-Null; Write-Host 'Turned silver on.' }
} catch { Write-Host "Silver is not available here ($($_.Exception.Message)); carrying on." }
$invoices = (Call GET "$base/collections") | Where-Object { $_.name -eq 'invoices' }
if (-not ($invoices.fields | Where-Object { $_.name -eq 'notes_vector' })) {
    Call POST "$base/collections/invoices/fields" @{ name = 'notes_vector'; type = 'vector'; dimensions = 256; embedFrom = @('notes') } | Out-Null
    Write-Host 'Added invoices.notes_vector (embedded from notes).'
}

# ---------------------------------------------------------------- Data
$rng = [System.Random]::new($Seed)
function Pick($items) { $items[$rng.Next($items.Count)] }
function Between([double]$lo, [double]$hi) { $lo + $rng.NextDouble() * ($hi - $lo) }

$countries = @(
    @{ code = 'NZ'; currency = 'NZD' }, @{ code = 'AU'; currency = 'AUD' }, @{ code = 'GB'; currency = 'GBP' },
    @{ code = 'US'; currency = 'USD' }, @{ code = 'DE'; currency = 'EUR' }, @{ code = 'IE'; currency = 'EUR' }
)
$first = @('Harbour', 'Summit', 'Kauri', 'Northwind', 'Bluegum', 'Riverside', 'Granite', 'Silverfern', 'Lakeside', 'Copper', 'Meadow', 'Atlas', 'Beacon', 'Cedar', 'Orchard', 'Tidewater')
$second = @('Foods', 'Logistics', 'Studio', 'Engineering', 'Traders', 'Software', 'Supplies', 'Health', 'Hospitality', 'Freight', 'Design', 'Energy')
$suffix = @('Ltd', 'Ltd', 'Limited', 'Inc', 'GmbH', 'Co', 'Group')
$managers = @('Aroha Ngata', 'James Wilson', 'Priya Sharma', 'Tom Clarke', 'Hana Kim', 'Sione Taufa', 'Emma Brown', 'Lukas Weber')
$segments = @('small_business', 'small_business', 'small_business', 'mid_market', 'mid_market', 'enterprise')
$notes = @('Paid on time every month.', 'Asked to split the invoice across two cost centres.', 'Disputed one line item; credit note issued.',
    'Pays by direct debit on the 20th.', 'Purchase order number required on every invoice.', 'Two reminders before payment last quarter.',
    'New contact in accounts payable since March.', 'Seasonal business: larger orders before Christmas.', 'Bank details changed; confirmed by phone.')
$sources = @('payment history', 'credit bureau', 'trade references', 'annual accounts')

function NextId([string]$prefix, [int]$n) { '{0}-{1:D5}' -f $prefix, $n }

$custs = @(); $invs = @(); $pays = @(); $reviews = @()
$invoiceNo = 1000
for ($i = 1; $i -le $Customers; $i++) {
    $country = Pick $countries
    $segment = Pick $segments
    $limit = switch ($segment) { 'enterprise' { [math]::Round((Between 50000 400000) / 5000, 0) * 5000 } 'mid_market' { [math]::Round((Between 10000 60000) / 1000, 0) * 1000 } default { [math]::Round((Between 1000 12000) / 500, 0) * 500 } }
    $custId = NextId 'CUS' $i
    $status = Pick @('active', 'active', 'active', 'active', 'active', 'on_hold', 'closed')
    $custs += @{ id = $custId; data = [ordered]@{
        name = "$(Pick $first) $(Pick $second) $(Pick $suffix)"; country = $country.code; segment = $segment; credit_limit = $limit; currency = $country.currency
        status = $status; account_manager = Pick $managers; employees = switch ($segment) { 'enterprise' { $rng.Next(250, 5000) } 'mid_market' { $rng.Next(40, 250) } default { $rng.Next(1, 40) } }
        customer_since = (Get-Date '2019-01-01').AddDays($rng.Next(0, 2500)).ToString('yyyy-MM-dd') } }

    for ($n = 1; $n -le $rng.Next(1, 9); $n++) {
        $invoiceNo++
        $issued = (Get-Date '2025-06-01').AddDays($rng.Next(0, 560))
        $amount = [math]::Round($limit * (Between 0.05 0.6), 2)
        $istatus = Pick @('paid', 'paid', 'paid', 'paid', 'sent', 'sent', 'overdue', 'draft', 'written_off')
        $invId = "INV-$invoiceNo"
        $invs += @{ id = $invId; data = [ordered]@{
            customer_id = $custId; number = $invId; amount = $amount; currency = $country.currency; issued_on = $issued.ToString('yyyy-MM-dd')
            due_on = $issued.AddDays(30).ToString('yyyy-MM-dd'); status = $istatus
            reminders_sent = if ($istatus -in 'overdue', 'written_off') { $rng.Next(1, 4) } else { 0 }; notes = Pick $notes } }
        if ($istatus -eq 'paid') {
            $pays += @{ id = "PAY-$invoiceNo"; data = [ordered]@{
                invoice_id = $invId; amount = $amount; paid_on = $issued.AddDays($rng.Next(3, 45)).ToString('yyyy-MM-dd')
                method = Pick @('bank_transfer', 'bank_transfer', 'direct_debit', 'card', 'other'); reference = "REF$($rng.Next(100000, 999999))" } }
        }
    }

    if ($rng.NextDouble() -lt 0.3) {
        $reviews += @{ id = NextId 'CR' $i; data = [ordered]@{
            customer_id = $custId; requested_limit = [math]::Round($limit * (Between 1.2 3) / 500, 0) * 500
            reviewed_on = (Get-Date '2025-09-01').AddDays($rng.Next(0, 450)).ToString('yyyy-MM-dd'); risk_rating = Pick @('low', 'low', 'medium', 'medium', 'high')
            source = Pick $sources; notes = Pick $notes } }
    }
}

# ---------------------------------------------------------------- Load, 500 at a time, through the write path
function Load([string]$table, $rows) {
    $applied = 0; $other = @{}; $clock = [System.Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -lt $rows.Count; $i += 500) {
        $chunk = $rows[$i..([math]::Min($i + 499, $rows.Count - 1))] | ForEach-Object {
            $data = [ordered]@{}; foreach ($k in $_.data.Keys) { if ($null -ne $_.data[$k]) { $data[$k] = $_.data[$k] } }
            @{ collection = $table; operation = 'create'; id = $_.id; data = $data; reason = 'demo data' }
        }
        $res = Call POST "$base/sync/push" @{ changes = @($chunk) }
        foreach ($r in $res.results) { if ($r.status -eq 'applied') { $applied++ } else { $other[$r.status] = 1 + [int]$other[$r.status] } }
    }
    $note = if ($other.Count) { ' (' + (($other.GetEnumerator() | ForEach-Object { "$($_.Value) $($_.Key)" }) -join ', ') + ')' } else { '' }
    Write-Host ('{0,-18} {1,6} rows added in {2,5:N1} s{3}' -f $table, $applied, $clock.Elapsed.TotalSeconds, $note)
    $applied
}

$watch = [System.Diagnostics.Stopwatch]::StartNew()
$total = (Load 'customers' $custs) + (Load 'invoices' $invs) + (Load 'payments' $pays) + (Load 'credit_reviews' $reviews)
Write-Host ("{0} rows in {1:N1} s. Open {2}/app?project={3}" -f $total, $watch.Elapsed.TotalSeconds, $Url, $pid_)
