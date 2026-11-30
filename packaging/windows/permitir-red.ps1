<#
.SYNOPSIS
  Lets the phone reach PhoneBox over Wi-Fi: a firewall rule for PhoneBoxAgent.exe (private networks only) and, when asked,
  the home network marked as Private. Run elevated by the installer (one administrator prompt); -Remove undoes the rule.
#>
param(
    [Parameter(Mandatory)][string]$Exe,
    [switch]$PrivateNetwork,
    [switch]$Remove
)
$ErrorActionPreference = 'Continue'
$name = 'PhoneBox (Wi-Fi)'
# the rules the old .bat files made have the same name: replaced, never doubled
netsh advfirewall firewall delete rule name="$name" | Out-Null
if ($Remove) { exit 0 }
netsh advfirewall firewall add rule name="$name" dir=in action=allow program="$Exe" protocol=TCP profile=private | Out-Null
if ($PrivateNetwork) {
    # a home network Windows set up as Public blocks the phone even with the rule above
    Get-NetConnectionProfile | Where-Object NetworkCategory -eq 'Public' |
        ForEach-Object { try { Set-NetConnectionProfile -InterfaceIndex $_.InterfaceIndex -NetworkCategory Private } catch { } }
}
exit 0
