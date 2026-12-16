# Uji kontrak Edge <-> backend dari sisi "Edge palsu" (tanpa kamera, tanpa C++).
# Setiap permintaan dan jawaban yang dipakai Edge dicoba sekali. Backend harus sudah jalan (dotnet run).
# Pemakaian: powershell -ExecutionPolicy Bypass -File scripts\smoke.ps1
. "$PSScriptRoot\Api.ps1"
$script:fail = 0
function Check([string]$name, [bool]$ok, [string]$detail = "") {
    if ($ok) { Write-Host "PASS  $name" } else { Write-Host "FAIL  $name  $detail"; $script:fail++ }
}
function RandomEmbedding { $b = New-Object byte[] 2048; (New-Object Random).NextBytes($b); [Convert]::ToBase64String($b) }
$sha = "4c06341c33c2ca1f86781dab0e829f88ad5b64be9fba56e56bc9ebdefc619e43"
$nrp = "99" + (Get-Random -Minimum 10000000 -Maximum 99999999)   # NRP acak: skrip aman diulang
$jpeg = [Convert]::ToBase64String([byte[]](0xFF, 0xD8, 0xFF, 0xD9))

# ---- dasar dan admin
Check "health 200" ((Invoke-Api GET /health).Status -eq 200)
Check "admin tanpa kunci 401" ((Invoke-Api GET /api/admin/users).Status -eq 401)
$r = Invoke-Api POST /api/admin/users @{ username = $nrp; name = "Uji Smoke"; role = "student"; password = "mahasiswa123" } -Admin
Check "tambah mahasiswa 201" ($r.Status -eq 201) $r.Text
Check "mahasiswa ganda 409" ((Invoke-Api POST /api/admin/users @{ username = $nrp; name = "x"; role = "student"; password = "mahasiswa123" } -Admin).Status -eq 409)
$dev = Invoke-Api POST /api/admin/devices @{ name = "smoke" } -Admin
Check "tambah perangkat 201 + token 43 huruf" ($dev.Status -eq 201 -and $dev.Json.token.Length -eq 43) $dev.Text
$token = $dev.Json.token

# ---- autentikasi perangkat
Check "galeri tanpa token 401" ((Invoke-Api GET /api/device/gallery).Status -eq 401)
Check "galeri token salah 401" ((Invoke-Api GET /api/device/gallery -Token "salah").Status -eq 401)

# ---- pendaftaran (POST /api/device/enrollments)
function EnrollBody([string]$n, [string]$s, [string[]]$poses) {
    $items = ($poses | ForEach-Object { '{"pose":"' + $_ + '","embedding":"' + (RandomEmbedding) + '","crop_png":""}' }) -join ","
    '{"nrp":"' + $n + '","model_sha256":"' + $s + '","poses":[' + $items + ']}'
}
$five = @("frontal", "right", "left", "up", "down")
Check "pendaftaran 4 pose 400" ((Invoke-Api POST /api/device/enrollments (EnrollBody $nrp $sha $five[0..3]) -Token $token).Status -eq 400)
Check "pendaftaran pose ganda 400" ((Invoke-Api POST /api/device/enrollments (EnrollBody $nrp $sha @("frontal", "frontal", "left", "up", "down")) -Token $token).Status -eq 400)
Check "pendaftaran NRP asing 404" ((Invoke-Api POST /api/device/enrollments (EnrollBody "1234" $sha $five) -Token $token).Status -eq 404)
Check "pendaftaran model lain 422" ((Invoke-Api POST /api/device/enrollments (EnrollBody $nrp ("0" * 64) $five) -Token $token).Status -eq 422)
$enr = Invoke-Api POST /api/device/enrollments (EnrollBody $nrp $sha $five) -Token $token
Check "pendaftaran sah 201" ($enr.Status -eq 201 -and $enr.Json.status -eq "submitted") $enr.Text
$approve = Invoke-Api POST "/api/admin/enrollments/$($enr.Json.enrollment_id)/approve" -Admin
Check "setujui 200 + versi galeri" ($approve.Status -eq 200 -and $approve.Json.gallery_version -like "g-*") $approve.Text
Check "setujui dua kali 409" ((Invoke-Api POST "/api/admin/enrollments/$($enr.Json.enrollment_id)/approve" -Admin).Status -eq 409)

# ---- galeri (GET /api/device/gallery)
$g = Invoke-Api GET /api/device/gallery -Token $token
$mine = @($g.Json.entries | Where-Object { $_.nrp -eq $nrp })
Check "galeri 200, schema 1, sha model" ($g.Status -eq 200 -and $g.Json.schema -eq 1 -and $g.Json.model_sha256 -eq $sha) $g.Text.Substring(0, [Math]::Min(200, $g.Text.Length))
Check "galeri berisi 5 pose NRP uji" ($mine.Count -eq 5)
Check "embedding 2048 byte" (([Convert]::FromBase64String($mine[0].embedding)).Length -eq 2048)
Check "ETag = versi" ($g.ETag -eq ('"' + $g.Json.version + '"')) $g.ETag
Check "If-None-Match sama -> 304" ((Invoke-Api GET /api/device/gallery -Token $token -IfNoneMatch $g.ETag).Status -eq 304)

# ---- presensi (POST /api/device/attendance-events)
$e1 = [guid]::NewGuid().ToString(); $e2 = [guid]::NewGuid().ToString()
function Ev([string]$id, [string]$n) {
    '{"event_id":"' + $id + '","nrp":"' + $n + '","occurred_at":"2026-12-10T01:23:45.678Z","similarity":0.51,"live_score":7.0,"tracklet_id":12,"gallery_version":"' + $g.Json.version + '","evidence_jpeg":"' + $jpeg + '"}'
}
$batch = '{"events":[' + (Ev $e1 $nrp) + ',' + (Ev $e2 "1234") + ',' + (Ev "bukan-uuid" $nrp) + ']}'
$b = Invoke-Api POST /api/device/attendance-events $batch -Token $token
$res = @($b.Json.receipts | ForEach-Object { "$($_.result)/$($_.reason)" }) -join " "
Check "batch: accepted, unknown_nrp, invalid_event" ($b.Status -eq 200 -and $res -eq "accepted/ rejected/unknown_nrp rejected/invalid_event") "$($b.Status) $res"
$again = Invoke-Api POST /api/device/attendance-events ('{"events":[' + (Ev $e1 $nrp) + ']}') -Token $token
Check "kirim ulang -> duplicate" ($again.Status -eq 200 -and $again.Json.receipts[0].result -eq "duplicate") $again.Text
Check "batch kosong 400" ((Invoke-Api POST /api/device/attendance-events '{"events":[]}' -Token $token).Status -eq 400)
$list = Invoke-Api GET "/api/admin/attendance-events?nrp=$nrp" -Admin
Check "tersimpan tepat 1 catatan" ($list.Status -eq 200 -and @($list.Json.items).Count -eq 1) $list.Text
Check "bukti foto bisa diambil" ((Invoke-Api GET "/api/admin/attendance-events/$(@($list.Json.items)[0].id)/evidence" -Admin).Status -eq 200)
Check "daftar catatan: kursor rusak -> 400" ((Invoke-Api GET "/api/admin/attendance-events?cursor=rusak!" -Admin).Status -eq 400)

# ---- kanal WebSocket (/api/device/channel)
$ws = New-Object System.Net.WebSockets.ClientWebSocket
$ws.Options.SetRequestHeader("Authorization", "Bearer $token")
$none = [Threading.CancellationToken]::None
$ws.ConnectAsync([Uri]($Global:ApiBase.Replace("http", "ws") + "/api/device/channel"), $none).GetAwaiter().GetResult()
function Send-Ws([string]$text) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($text)
    $ws.SendAsync((New-Object 'ArraySegment[byte]' -ArgumentList @(, $bytes)), "Text", $true, $none).GetAwaiter().GetResult() | Out-Null
}
function Receive-Ws([int]$timeoutMs) {
    $buffer = New-Object byte[] 4096
    $cts = New-Object Threading.CancellationTokenSource $timeoutMs
    try {
        $r = $ws.ReceiveAsync((New-Object 'ArraySegment[byte]' -ArgumentList @(, $buffer)), $cts.Token).GetAwaiter().GetResult()
        return [Text.Encoding]::UTF8.GetString($buffer, 0, $r.Count)
    } catch { return $null }
}
function Status([string]$version) { '{"type":"status","app_state":"running","gallery_version":"' + $version + '","pending":0,"rejected":0,"last_frame_age_ms":41}' }
Send-Ws (Status "versi-lama")
$m1 = Receive-Ws 3000; $m2 = Receive-Ws 3000
Check "status versi lama -> status_ack lalu reconcile" ($m1 -like '*status_ack*' -and $m2 -like '*reconcile*') "$m1 | $m2"
$current = (Invoke-Api GET /api/device/gallery -Token $token).Json.version
Send-Ws (Status $current)
$m3 = Receive-Ws 3000; $m4 = Receive-Ws 1500
Check "status versi sama -> hanya status_ack" ($m3 -like '*status_ack*' -and $null -eq $m4) "$m3 | $m4"
$devices = Invoke-Api GET /api/admin/devices -Admin
$me = @($devices.Json | Where-Object { $_.id -eq $dev.Json.device_id })[0]
Check "status terakhir tersimpan" ($null -ne $me.last_seen_at -and $me.last_status.pending -eq 0) $devices.Text

# ---- cabut token
Check "cabut perangkat 204" ((Invoke-Api POST "/api/admin/devices/$($dev.Json.device_id)/revoke" -Admin).Status -eq 204)
Check "token dicabut -> 401" ((Invoke-Api GET /api/device/gallery -Token $token).Status -eq 401)

Write-Host ""
if ($script:fail -eq 0) { Write-Host "SEMUA LULUS"; exit 0 } else { Write-Host "$script:fail GAGAL"; exit 1 }
