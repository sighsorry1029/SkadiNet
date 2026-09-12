param([Parameter(Mandatory = $true)][string]$Metadata)
$ErrorActionPreference = 'Stop'
# ILSpy/Mono.Cecil snapshot metadata retains original private/public access and never executes Player.
$rows = @(Get-Content -LiteralPath $Metadata | ForEach-Object { $_ | ConvertFrom-Json })
$expected = @(
    @('field', 'Player Player::m_localPlayer', 'Public, Static'),
    @('field', 'UnityEngine.Vector3 Player::m_teleportFromPos', 'Private'),
    @('field', 'UnityEngine.Vector3 Player::m_teleportTargetPos', 'Private'),
    @('field', 'System.Boolean Player::m_distantTeleport', 'Private'),
    @('field', 'System.Collections.Generic.List`1<ZDO> ZNetScene::m_tempCurrentObjects', 'Private, InitOnly'),
    @('field', 'System.Collections.Generic.List`1<ZDO> ZNetScene::m_tempCurrentDistantObjects', 'Private, InitOnly'),
    @('method', 'System.Boolean Player::IsTeleporting()', 'Public, Virtual, HideBySig'),
    @('method', 'System.Boolean ZoneSystem::FindFloor(UnityEngine.Vector3,System.Single&)', 'Public, HideBySig'),
    @('method', 'ZoneSystem ZoneSystem::get_instance()', 'Public, Static, HideBySig, SpecialName'),
    @('method', 'System.Void ZNetScene::CreateDestroyObjects()', 'Private, HideBySig'),
    @('method', 'System.Boolean ZNetScene::IsAreaReady(UnityEngine.Vector3)', 'Public, HideBySig'),
    @('method', 'System.Void ZNet::OnNewConnection(ZNetPeer)', 'Private, HideBySig')
)
foreach ($case in $expected) {
    $found = @($rows | Where-Object { $_.kind -eq $case[0] -and $_.name -ceq $case[1] })
    if ($found.Count -ne 1 -or $found[0].attributes -cne $case[2]) { throw "Original contract changed: $($case[1])" }
}
[pscustomobject]@{Contracts=$expected.Count; Mvid=($rows | Where-Object kind -eq assembly).mvid; Metadata=(Resolve-Path $Metadata).Path; Passed=$true; Scope='Original contract metadata only; not runtime Prepare or Harmony installation.'} | ConvertTo-Json
