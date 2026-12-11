<#
.SYNOPSIS
    Deploys the LumenBox WARP broker (broker\worker.js) to your Cloudflare account.

.DESCRIPTION
    Needed, once:
      - A Cloudflare Zero Trust organization (free), with the device profile in Include mode 100.96.0.0/12
        and the Gateway proxy (TCP and UDP) turned on.
      - A Cloudflare API token saved in a text file (-ApiTokenFile), with these account permissions:
          Workers Scripts: Edit · Zero Trust: Edit · Access: Service Tokens: Edit · Access: Apps and Policies: Read
          (and, for invitation links, Workers KV Storage: Edit)
    The script:
      1. creates (only once) the "LumenBox public" service token, which every device enrolls with;
      2. creates the "LumenBox: isolate" Gateway rule, which blocks traffic between WARP devices that are not
         in the same group;
      3. creates the "lumenbox-links" KV namespace for invitation links;
      4. uploads the Worker with its variables and publishes it at <name>.<your-subdomain>.workers.dev;
      5. checks /v1/info and says whether the token still has to be allowed in "Device enrollment permissions".
    It never shows the API token or the service token secret.
#>
param(
    [Parameter(Mandatory)][string]$ApiTokenFile,
    [string]$Organization,
    [string]$Name = 'lumenbox-broker',
    [string]$StateFile   # default: broker-enroll.json next to the API token file
)
$ErrorActionPreference = 'Stop'
if (-not $StateFile) { $StateFile = Join-Path (Split-Path -Parent (Resolve-Path $ApiTokenFile)) 'broker-enroll.json' }
Add-Type -AssemblyName System.Net.Http, System.Security
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$token = (Get-Content $ApiTokenFile -Raw).Trim()
if ($token.Length -lt 30) { throw "The file $ApiTokenFile doesn't seem to have an API token." }
$headers = @{ Authorization = "Bearer $token" }

function Invoke-Cf([string]$Method, [string]$Path, $Body) {
    $p = @{ Method = $Method; Uri = "https://api.cloudflare.com/client/v4$Path"; Headers = $headers; ContentType = 'application/json; charset=utf-8' }
    if ($null -ne $Body) { $p.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 10 -Compress)) }
    try { $r = Invoke-RestMethod @p } catch {
        $msg = $_.ErrorDetails.Message
        throw "Cloudflare $Method $Path -> $($_.Exception.Message) $msg"
    }
    if (-not $r.success) { throw "Cloudflare $Method $Path -> $(($r.errors | ForEach-Object message) -join '; ')" }
    $r.result
}

# 0. Account and organization
$accounts = @(Invoke-Cf GET '/accounts')
if ($accounts.Count -ne 1) { throw "The token sees $($accounts.Count) accounts; leave only one in its permissions." }
$acc = $accounts[0].id
"Account: $($accounts[0].name)"
if (-not $Organization) {
    $Organization = (Invoke-Cf GET "/accounts/$acc/access/organizations").auth_domain -replace '\.cloudflareaccess\.com$', ''
}
"Organization: $Organization"

# 1. Public service token (saved encrypted for this Windows user)
$enroll = $null
if (Test-Path $StateFile) {
    $s = Get-Content $StateFile -Raw | ConvertFrom-Json
    $sec = [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([Convert]::FromBase64String($s.secret), $null, 'CurrentUser'))
    $enroll = [pscustomobject]@{ id = $s.id; client_id = $s.client_id; client_secret = $sec }
    $exists = @(Invoke-Cf GET "/accounts/$acc/access/service_tokens") | Where-Object id -eq $enroll.id
    if (-not $exists) { "The saved service token no longer exists; creating another one."; $enroll = $null }
    elseif ($exists.name -ne 'LumenBox public') {
        # Same token, but its name is set again in case it was changed in the dashboard.
        Invoke-Cf PUT "/accounts/$acc/access/service_tokens/$($enroll.id)" @{ name = 'LumenBox public' } | Out-Null
        "Service token renamed to 'LumenBox public'."
    }
}
if (-not $enroll) {
    $t = Invoke-Cf POST "/accounts/$acc/access/service_tokens" @{ name = 'LumenBox public'; duration = 'forever' }
    $enroll = [pscustomobject]@{ id = $t.id; client_id = $t.client_id; client_secret = $t.client_secret }
    $prot = [Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($t.client_secret), $null, 'CurrentUser'))
    @{ id = $t.id; client_id = $t.client_id; secret = $prot } | ConvertTo-Json | Set-Content $StateFile -Encoding UTF8
    "Service token 'LumenBox public' created."
} else { "Service token 'LumenBox public': already existed." }

# 2. Isolation rule
# Careful: net.src.ip is the home's public IP; the source's WARP IP (100.96.x.x) is net.src.internal_src_ip.
$isolate = @{
    name = 'LumenBox: isolate'; description = 'Blocks traffic between WARP devices that are not in the same LumenBox group.'
    action = 'block'; enabled = $true; filters = @('l4'); precedence = 900000
    traffic = 'net.src.internal_src_ip in {100.96.0.0/12} and net.dst.ip in {100.96.0.0/12}'
}
$rules = @(Invoke-Cf GET "/accounts/$acc/gateway/rules")
# By name or, if it was renamed in the dashboard, by what it does.
$old = $rules | Where-Object { $_.name -eq $isolate.name -or ($_.action -eq 'block' -and $_.traffic -eq $isolate.traffic) } | Select-Object -First 1
if (-not $old) {
    Invoke-Cf POST "/accounts/$acc/gateway/rules" $isolate | Out-Null
    "Rule 'LumenBox: isolate' created."
} elseif ($old.name -ne $isolate.name -or $old.traffic -ne $isolate.traffic -or -not $old.enabled -or $old.action -ne 'block') {
    $isolate.precedence = $old.precedence
    Invoke-Cf PUT "/accounts/$acc/gateway/rules/$($old.id)" $isolate | Out-Null
    "Rule 'LumenBox: isolate' updated."
} else { "Rule 'LumenBox: isolate': already existed." }

# 3. KV namespace for the invitation links (optional: without "Workers KV Storage: Edit" the broker works, without links)
$kvId = $null
try {
    $kvs = @(Invoke-Cf GET "/accounts/$acc/storage/kv/namespaces?per_page=100")
    $kv = $kvs | Where-Object title -eq 'lumenbox-links' | Select-Object -First 1
    if (-not $kv) { $kv = Invoke-Cf POST "/accounts/$acc/storage/kv/namespaces" @{ title = 'lumenbox-links' }; "KV namespace 'lumenbox-links' created." }
    else { "KV namespace 'lumenbox-links': already existed." }
    $kvId = $kv.id
} catch { "WARNING: no KV namespace ($($_.Exception.Message)): invitation links won't be available. Give the token 'Workers KV Storage: Edit' and deploy again." }

# 4. Worker
$code = Get-Content (Join-Path $PSScriptRoot '..\broker\worker.js') -Raw -Encoding UTF8
function Send-Worker([bool]$WithRateLimit) {
    $bindings = @(
        @{ type = 'plain_text'; name = 'ACCOUNT_ID'; text = $acc },
        @{ type = 'plain_text'; name = 'ORG'; text = $Organization },
        @{ type = 'secret_text'; name = 'API_TOKEN'; text = $token },
        @{ type = 'secret_text'; name = 'ENROLL_ID'; text = $enroll.client_id },
        @{ type = 'secret_text'; name = 'ENROLL_SECRET'; text = $enroll.client_secret }
    )
    if ($WithRateLimit) { $bindings += @{ type = 'ratelimit'; name = 'RL'; namespace_id = '4201'; simple = @{ limit = 5; period = 60 } } }
    if ($kvId) { $bindings += @{ type = 'kv_namespace'; name = 'LINKS'; namespace_id = $kvId } }
    $meta = @{ main_module = 'worker.js'; compatibility_date = '2026-11-01'; bindings = $bindings } | ConvertTo-Json -Depth 6 -Compress
    $http = New-Object Net.Http.HttpClient
    $form = New-Object Net.Http.MultipartFormDataContent
    $res = $null
    try {
        $http.DefaultRequestHeaders.Authorization = New-Object Net.Http.Headers.AuthenticationHeaderValue('Bearer', $token)
        $m = New-Object Net.Http.StringContent($meta, [Text.Encoding]::UTF8, 'application/json'); $form.Add($m, 'metadata')
        $f = New-Object Net.Http.ByteArrayContent(, [Text.Encoding]::UTF8.GetBytes($code))
        $f.Headers.ContentType = New-Object Net.Http.Headers.MediaTypeHeaderValue('application/javascript+module')
        $form.Add($f, 'worker.js', 'worker.js')
        $res = $http.PutAsync("https://api.cloudflare.com/client/v4/accounts/$acc/workers/scripts/$Name", $form).Result
        $txt = $res.Content.ReadAsStringAsync().Result
        if (-not $res.IsSuccessStatusCode) {
            try { return (($txt | ConvertFrom-Json).errors.message -join '; ') }
            catch { return "HTTP $([int]$res.StatusCode): $txt" }
        }
        return $null
    } finally {
        if ($res) { $res.Dispose() }
        $form.Dispose()
        $http.Dispose()
    }
}
$err = Send-Worker $true
if ($err) { "No request limit ($err); uploading it without it."; $err = Send-Worker $false }
if ($err) { throw "I couldn't upload the Worker: $err" }
"Worker '$Name' uploaded."

$sub = $null
try { $sub = (Invoke-Cf GET "/accounts/$acc/workers/subdomain").subdomain } catch { }
if (-not $sub) {
    # The account has no workers.dev subdomain yet: a neutral one (it is public and can't repeat across accounts).
    $sub = 'lumenbox-' + -join ((1..6) | ForEach-Object { [char[]]'abcdefghijkmnpqrstuvwxyz23456789' | Get-Random })
    $sub = (Invoke-Cf PUT "/accounts/$acc/workers/subdomain" @{ subdomain = $sub }).subdomain
    "workers.dev subdomain created: $sub"
}
Invoke-Cf POST "/accounts/$acc/workers/scripts/$Name/subdomain" @{ enabled = $true; previews_enabled = $false } | Out-Null
$url = "https://$Name.$sub.workers.dev"

# 5. Checks
$ok = $false
for ($i = 0; $i -lt 12 -and -not $ok; $i++) {
    try { $info = Invoke-RestMethod "$url/v1/info" -TimeoutSec 10; $ok = $info.ok } catch { Start-Sleep 5 }
}
if (-not $ok) { "WARNING: $url/v1/info doesn't respond yet (the new subdomain can take a few minutes)." } else { "Responds: $url (organization $($info.org))." }

try {
    $warpApp = @(Invoke-Cf GET "/accounts/$acc/access/apps") | Where-Object type -eq 'warp' | Select-Object -First 1
    $pols = if ($warpApp) { @($warpApp.policies) } else { @() }
    $json = $pols | ConvertTo-Json -Depth 10
    if ($json -match 'any_valid_service_token' -or $json -match [regex]::Escape($enroll.id)) { 'Device enrollment permissions: the token is already allowed.' }
    else { 'MISSING: in Zero Trust > Settings > WARP Client > Device enrollment permissions, add a ''Service Auth'' rule that includes ''Any Access Service Token'' (or the ''LumenBox public'' token).' }
} catch { "I couldn't check Device enrollment permissions ($($_.Exception.Message)). Check it by hand: it has to allow the 'LumenBox public' token." }

$url | Set-Content (Join-Path $PSScriptRoot '..\broker\url.txt') -Encoding ASCII
"URL saved in broker\url.txt."
