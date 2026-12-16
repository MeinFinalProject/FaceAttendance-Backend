# Fungsi bantu kecil untuk memanggil backend dari PowerShell (Windows PowerShell 5.1 maupun PowerShell 7).
# Memakai HttpClient .NET langsung supaya kode status 4xx/5xx bisa dibaca tanpa exception.
#   . .\scripts\Api.ps1            (titik di depan = muat fungsi ke sesi ini)
#   $r = Invoke-Api POST /api/auth/login @{ username = "3123600025"; password = "mahasiswa123" }
#   $r.Status ; $r.Json.role
# Cookie login disimpan otomatis (CookieContainer), jadi panggilan berikutnya sudah "masuk".
Add-Type -AssemblyName System.Net.Http

if (-not $Global:ApiBase) { $Global:ApiBase = "http://127.0.0.1:5080" }
if (-not $Global:AdminKey) { $Global:AdminKey = "dev-admin-key" }
$handler = New-Object System.Net.Http.HttpClientHandler
$handler.UseProxy = $false                      # langsung ke server lokal, jangan lewat proxy sistem
$Global:ApiCookies = New-Object System.Net.CookieContainer
$handler.CookieContainer = $Global:ApiCookies   # cookie sesi portal (face_attendance_session)
$Global:ApiClient = New-Object System.Net.Http.HttpClient $handler
$Global:ApiClient.Timeout = [TimeSpan]::FromSeconds(30)

function Invoke-Api {
    param(
        [string]$Method,
        [string]$Path,
        $Body = $null,
        [switch]$Admin,
        [string]$Token = "",
        [string]$IfNoneMatch = "",
        [string]$IfMatch = ""
    )
    $request = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::new($Method)), ($Global:ApiBase + $Path)
    if ($Admin) { $request.Headers.Add("X-Admin-Key", $Global:AdminKey) }
    if ($Token) { $request.Headers.Add("Authorization", "Bearer $Token") }
    if ($IfNoneMatch) { $request.Headers.TryAddWithoutValidation("If-None-Match", $IfNoneMatch) | Out-Null }
    if ($IfMatch) { $request.Headers.TryAddWithoutValidation("If-Match", $IfMatch) | Out-Null }
    if ($null -ne $Body) {
        $json = if ($Body -is [string]) { $Body } else { $Body | ConvertTo-Json -Depth 10 -Compress }
        $request.Content = New-Object System.Net.Http.StringContent $json, ([System.Text.Encoding]::UTF8), "application/json"
    }
    $response = $Global:ApiClient.SendAsync($request).GetAwaiter().GetResult()
    $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $parsed = $null
    if ($text) { try { $parsed = $text | ConvertFrom-Json } catch { } }
    $etag = $null
    if ($response.Headers.ETag) { $etag = $response.Headers.ETag.ToString() }
    [pscustomobject]@{ Status = [int]$response.StatusCode; Json = $parsed; Text = $text; ETag = $etag }
}
