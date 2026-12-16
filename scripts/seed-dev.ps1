# Isi backend pengembangan dengan data nyata dari folder Edge (aman diulang: data yang sudah ada dilewati):
#   1. satu dosen (juga dosen wali)          username 198501012010011001, password dosen12345
#   2. setiap folder data\enroll\<nrp>       -> mahasiswa, password mahasiswa123, dosen wali = dosen di atas
#   3. ruang D4-201, satu kelas, jadwal Senin-Jumat 07:00-17:00 (buka 15 menit lebih awal, terlambat setelah 15 menit)
#   4. KRS semua mahasiswa = kelas itu, langsung disetujui
#   5. satu perangkat di ruang D4-201 -> token ditulis ke data\device.json milik Edge
# Pemakaian (backend harus sudah jalan):
#   powershell -ExecutionPolicy Bypass -File scripts\seed-dev.ps1 -EdgeData C:\Users\maakb\fp\edge\data
param(
    [Parameter(Mandatory = $true)][string]$EdgeData,
    [string]$DeviceName = "Laptop pengembangan",
    [string]$Term = "2026-Ganjil"
)
. "$PSScriptRoot\Api.ps1"
$lecturer = "198501012010011001"
$room = "D4-201"

$r = Invoke-Api POST /api/admin/users @{ username = $lecturer; name = "Dosen Pengembangan"; role = "lecturer"; password = "dosen12345" } -Admin
Write-Host "dosen ${lecturer}: $($r.Status)"            # 201 = baru, 409 = sudah ada
$r = Invoke-Api POST /api/admin/rooms @{ code = $room; name = "Lab D4 201" } -Admin
Write-Host "ruang ${room}: $($r.Status)"

$nrps = @(Get-ChildItem -Directory (Join-Path $EdgeData "enroll") | Where-Object { -not $_.Name.StartsWith(".") } | ForEach-Object { $_.Name })
foreach ($nrp in $nrps) {
    $r = Invoke-Api POST /api/admin/users @{ username = $nrp; name = "Mahasiswa $nrp"; role = "student"; password = "mahasiswa123"; advisor_username = $lecturer } -Admin
    Write-Host "mahasiswa ${nrp}: $($r.Status)"
}

# Kelas dan jadwalnya hanya dibuat sekali (dicari dulu lewat kode mata kuliah).
$classId = @((Invoke-Api GET /api/admin/classes -Admin).Json | Where-Object { $_ -and $_.course_code -eq "TA001" -and $_.term -eq $Term })[0].id
if (-not $classId) {
    $class = Invoke-Api POST /api/admin/classes @{ term = $Term; course_code = "TA001"; course_name = "Uji Sistem Presensi"; group = "3 D4 IT A"; lecturer_username = $lecturer } -Admin
    $classId = $class.Json.id
    foreach ($day in 1..5) {   # 1 = Senin ... 5 = Jumat
        $s = Invoke-Api POST /api/admin/schedules @{ class_id = $classId; day = $day; start = "07:00"; end = "17:00"; room_code = $room; early_minutes = 15; late_minutes = 15 } -Admin
        Write-Host "jadwal hari ${day}: $($s.Status)"
    }
}
Write-Host "kelas TA001: id $classId"
foreach ($nrp in $nrps) {
    $k = Invoke-Api POST /api/admin/krs @{ username = $nrp; class_ids = @($classId) } -Admin
    Write-Host "KRS ${nrp}: $($k.Status)"
}

$device = Invoke-Api POST /api/admin/devices @{ name = $DeviceName; room_code = $room } -Admin
if ($device.Status -ne 201) { throw "Gagal membuat perangkat: $($device.Status) $($device.Text)" }
$config = @{ server_url = $Global:ApiBase; token = $device.Json.token } | ConvertTo-Json
# UTF-8 tanpa BOM (Set-Content -Encoding UTF8 di PowerShell 5.1 menambahkan BOM)
[System.IO.File]::WriteAllText((Join-Path $EdgeData "device.json"), $config, (New-Object System.Text.UTF8Encoding $false))
Write-Host "perangkat $($device.Json.device_id) di ruang $room dibuat; token ditulis ke $(Join-Path $EdgeData 'device.json')"
