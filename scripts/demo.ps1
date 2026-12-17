<#
.SYNOPSIS
  Walks through Anchorbase end to end against a locally running server.

.DESCRIPTION
  Start the server first (dotnet run --project src/Anchorbase.Api), then run this script.
  It creates a fresh project each time, so it is safe to run repeatedly.
  Needs PowerShell 7.
#>
param(
    [string]$BaseUrl = "http://localhost:5310",
    [string]$AdminKey = "dev-admin-key"
)

$ErrorActionPreference = "Stop"

function Invoke-Anchor {
    param([string]$Method, [string]$Path, [string]$Key, $Body)
    $params = @{
        Method             = $Method
        Uri                = "$BaseUrl$Path"
        Headers            = @{ Authorization = "Bearer $Key" }
        SkipHttpErrorCheck = $true
    }
    if ($null -ne $Body) {
        $params.ContentType = "application/json"
        $params.Body = ($Body | ConvertTo-Json -Depth 10)
    }
    $res = Invoke-WebRequest @params
    $json = if ($res.Content) { $res.Content | ConvertFrom-Json } else { $null }
    [pscustomobject]@{ Status = [int]$res.StatusCode; Body = $json }
}

function Write-Step([string]$Text) { Write-Host "`n== $Text" -ForegroundColor Cyan }
function Write-Result([string]$Text) { Write-Host "   $Text" }

Write-Step "Where does the data live?"
$residency = Invoke-RestMethod "$BaseUrl/v1/residency"
Write-Result "Region $($residency.region), $($residency.database)"

Write-Step "Platform admin creates a project (and gets its first owner key)"
$created = Invoke-Anchor POST "/v1/projects" $AdminKey @{ name = "Billing demo $(Get-Date -Format 'HH:mm:ss')" }
$projectId = $created.Body.project.id
$ownerKey = $created.Body.ownerKey.secret
Write-Result "Project $projectId pinned to $($created.Body.project.region)"
$p = "/v1/projects/$projectId"

Write-Step "Admin key cannot read project data"
$adminRead = Invoke-Anchor GET "$p/collections" $AdminKey
Write-Result "HTTP $($adminRead.Status): $($adminRead.Body.message)"

Write-Step "Owner installs the billing pack"
$pack = Invoke-Anchor POST "$p/packs/billing/install" $ownerKey
Write-Result "Collections: $($pack.Body.created -join ', ')"
Write-Result "Agent roles: $(($pack.Body.roles | ForEach-Object name) -join ', ')"

Write-Step "Owner adds a customer (applied straight away)"
$customer = Invoke-Anchor POST "$p/collections/customers/records" $ownerKey @{
    data = @{ name = "Harbour Foods Ltd"; country = "NZ"; segment = "mid_market"; credit_limit = 5000; currency = "NZD"; status = "active"; employees = 42 }
}
$customerId = $customer.Body.id
Write-Result "HTTP $($customer.Status): customer $customerId, version $($customer.Body.version)"

Write-Step "Schema is enforced (status must be active, on_hold or closed)"
$bad = Invoke-Anchor POST "$p/collections/customers/records" $ownerKey @{ data = @{ name = "Acme"; country = "NZ"; status = "vip" } }
Write-Result "HTTP $($bad.Status): $($bad.Body.errors -join ' ')"

Write-Step "Owner creates an agent key with the billing-assistant role"
$agent = Invoke-Anchor POST "$p/keys" $ownerKey @{ name = "billing assistant"; kind = "agent"; role = "billing/billing-assistant" }
$agentKey = $agent.Body.secret
Write-Result "Agent key $($agent.Body.key.id) with $($agent.Body.key.grants.Count) grants"

Write-Step "Agent records a credit review (its role allows this without approval)"
$review = Invoke-Anchor POST "$p/collections/credit_reviews/records" $agentKey @{
    data = @{ customer_id = $customerId; requested_limit = 50000; reviewed_on = "2026-10-02"; risk_rating = "medium"; source = "payment history" }
}
Write-Result "HTTP $($review.Status): applied, version $($review.Body.version)"

Write-Step "Agent drafts an invoice (needs a person to approve)"
$invoiceId = [guid]::NewGuid().ToString()
$proposal = Invoke-Anchor POST "$p/collections/invoices/records" $agentKey @{
    id     = $invoiceId
    data   = @{ customer_id = $customerId; number = "INV-1042"; amount = 12400; currency = "NZD"; issued_on = "2026-10-03"; status = "draft" }
    reason = "Drafted from the October order"
}
$proposalId = $proposal.Body.proposal.id
Write-Result "HTTP $($proposal.Status): $($proposal.Body.status), proposal $proposalId"
$notYet = Invoke-Anchor GET "$p/collections/invoices/records/$invoiceId" $ownerKey
Write-Result "Invoice exists yet? HTTP $($notYet.Status)"

Write-Step "Agent tries to approve its own proposal"
$selfApprove = Invoke-Anchor POST "$p/proposals/$proposalId/approve" $agentKey @{}
Write-Result "HTTP $($selfApprove.Status): $($selfApprove.Body.message)"

Write-Step "Agent tries to delete a customer"
$del = Invoke-Anchor DELETE "$p/collections/customers/records/$customerId" $agentKey
Write-Result "HTTP $($del.Status): $($del.Body.message)"

Write-Step "Owner reviews pending proposals and approves"
$pending = Invoke-Anchor GET "$p/proposals?status=pending" $ownerKey
foreach ($item in $pending.Body) { Write-Result "$($item.id): $($item.operation) $($item.collection) by $($item.proposedByName): $($item.reason)" }
$approved = Invoke-Anchor POST "$p/proposals/$proposalId/approve" $ownerKey @{ note = "Matches the order" }
Write-Result "HTTP $($approved.Status): proposal $($approved.Body.proposal.status), invoice version $($approved.Body.record.version)"

Write-Step "Owner sends the invoice, then a stale update is refused"
$v2 = Invoke-Anchor PATCH "$p/collections/invoices/records/$invoiceId" $ownerKey @{ data = @{ status = "sent" }; baseVersion = 1 }
Write-Result "HTTP $($v2.Status): version $($v2.Body.version), status $($v2.Body.data.status)"
$stale = Invoke-Anchor PATCH "$p/collections/invoices/records/$invoiceId" $ownerKey @{ data = @{ amount = 1 }; baseVersion = 1 }
Write-Result "HTTP $($stale.Status): $($stale.Body.message)"

Write-Step "History of the invoice, from the audit log"
$history = Invoke-Anchor GET "$p/collections/invoices/records/$invoiceId/history" $ownerKey
foreach ($h in $history.Body) { Write-Result "#$($h.seq) $($h.action) by $($h.actorName) ($($h.actorKind))" }

Write-Step "The invoice as it stood before it was sent (asOf)"
$approvedSeq = ($history.Body | Where-Object action -eq "record.created").seq
$then = Invoke-Anchor GET "$p/collections/invoices/records/$($invoiceId)?asOf=$approvedSeq" $ownerKey
Write-Result "At seq $approvedSeq status was '$($then.Body.data.status)'"

Write-Step "Sync: an offline client pulls everything, then only what changed"
$pull = Invoke-Anchor GET "$p/sync/pull?since=0" $ownerKey
Write-Result "First pull: $($pull.Body.changes.Count) records, cursor $($pull.Body.cursor)"
Invoke-Anchor PATCH "$p/collections/customers/records/$customerId" $ownerKey @{ data = @{ employees = 45 } } | Out-Null
$pull2 = Invoke-Anchor GET "$p/sync/pull?since=$($pull.Body.cursor)" $ownerKey
Write-Result "Second pull: $($pull2.Body.changes.Count) change ($($pull2.Body.changes[0].collection)/$($pull2.Body.changes[0].id))"

Write-Step "Audit chain verification"
$verify = Invoke-Anchor GET "$p/audit/verify" $ownerKey
Write-Result "Valid: $($verify.Body.valid), $($verify.Body.entries) entries, head $($verify.Body.head.Substring(0, 16))..."

Write-Host "`nKeep playing with this project:" -ForegroundColor Green
Write-Host "   Project:   $projectId"
Write-Host "   Owner key: $ownerKey"
Write-Host "   Agent key: $agentKey"
Write-Host "`nConnect Claude Code to it as the agent:" -ForegroundColor Green
Write-Host "   claude mcp add --transport http anchorbase $BaseUrl/mcp --header `"Authorization: Bearer $agentKey`""
