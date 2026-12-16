# Setujui semua pendaftaran yang masih menunggu (setelah Edge menjalankan mode unggah).
# Pemakaian: powershell -ExecutionPolicy Bypass -File scripts\approve-all.ps1
. "$PSScriptRoot\Api.ps1"
$list = Invoke-Api GET "/api/admin/enrollments?status=submitted" -Admin
foreach ($e in @($list.Json)) {
    if ($null -eq $e) { continue }
    $r = Invoke-Api POST "/api/admin/enrollments/$($e.id)/approve" -Admin
    Write-Host ("pendaftaran {0} ({1}): {2}, galeri {3}" -f $e.id, $e.nrp, $r.Status, $r.Json.gallery_version)
}
