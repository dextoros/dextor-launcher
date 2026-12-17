# Lets build-portable.bat sign with a .pfx without putting its password on a command line.
#
# signtool takes a PFX password only as "/p <password>", and a command line can be read by
# every other program of the same user while the tool runs, and ends up in build logs. So
# the certificate is put into the current user's store for the duration of the signing and
# signtool is given its thumbprint ("/sha1") instead; the password never leaves the
# environment variable it was set in.
#
#   import-signing-pfx.ps1                      reads DEXTOR_SIGN_PFX and DEXTOR_SIGN_PASSWORD,
#                                               prints "<thumbprint>;imported" or, when the
#                                               certificate was in the store already,
#                                               "<thumbprint>;present"
#   import-signing-pfx.ps1 -Remove <thumbprint> removes the certificate and its private key
#                                               again (only call it for "imported")
#
# Windows PowerShell 5.1 and PowerShell 7 both run it; nothing but .NET is used.
param(
    [string]$Remove
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security

$storeName = [System.Security.Cryptography.X509Certificates.StoreName]::My
$storeLocation = [System.Security.Cryptography.X509Certificates.StoreLocation]::CurrentUser
$byThumbprint = [System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint

function Open-Store {
    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($storeName, $storeLocation)
    $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    return $store
}

function Remove-PrivateKey {
    param([System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate)

    # A key the import created stays on disk after the certificate is gone unless it is
    # deleted itself. CNG and legacy CSP keys are deleted differently.
    $keys = @()
    try { $keys += [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Certificate) } catch { }
    try { $keys += [System.Security.Cryptography.X509Certificates.ECDsaCertificateExtensions]::GetECDsaPrivateKey($Certificate) } catch { }
    foreach ($key in $keys) {
        if ($null -eq $key) { continue }
        if ($key.PSObject.Properties.Name -contains 'Key' -and $key.Key -is [System.Security.Cryptography.CngKey]) {
            $key.Key.Delete()
        }
        elseif ($key -is [System.Security.Cryptography.RSACryptoServiceProvider]) {
            $key.PersistKeyInCsp = $false
            $key.Clear()
        }
    }
}

if ($Remove) {
    $thumbprint = ($Remove -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
    if ($thumbprint.Length -ne 40) { throw 'A certificate thumbprint (40 hex digits) is required.' }
    $store = Open-Store
    try {
        foreach ($certificate in $store.Certificates.Find($byThumbprint, $thumbprint, $false)) {
            Remove-PrivateKey $certificate
            $store.Remove($certificate)
        }
    }
    finally {
        $store.Close()
    }
    return
}

$pfxPath = $env:DEXTOR_SIGN_PFX
if ([string]::IsNullOrWhiteSpace($pfxPath) -or -not (Test-Path -LiteralPath $pfxPath -PathType Leaf)) {
    throw 'DEXTOR_SIGN_PFX does not name an existing .pfx file.'
}
$pfxPath = (Resolve-Path -LiteralPath $pfxPath).ProviderPath
# An empty password is a valid PFX password; the variable may also be unset.
$password = if ($null -eq $env:DEXTOR_SIGN_PASSWORD) { '' } else { $env:DEXTOR_SIGN_PASSWORD }

# The thumbprint is the SHA-1 of the certificate itself, so it is read from the public part
# first, without creating a key on disk.
$collection = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2Collection
$collection.Import($pfxPath, $password, [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
$signing = $collection | Where-Object { $_.HasPrivateKey } | Select-Object -First 1
if ($null -eq $signing) { throw 'The .pfx holds no certificate with a private key.' }
$thumbprint = $signing.Thumbprint

$store = Open-Store
try {
    if ($store.Certificates.Find($byThumbprint, $thumbprint, $false).Count -gt 0) {
        # Already installed by the owner: used as it is and left where it is.
        Write-Output "$thumbprint;present"
    }
    else {
        # Kept in the user's own key store, not exportable, until -Remove deletes it.
        $flags = [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::UserKeySet -bor
            [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::PersistKeySet
        $persisted = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2Collection
        $persisted.Import($pfxPath, $password, $flags)
        $certificate = $persisted | Where-Object { $_.Thumbprint -eq $thumbprint } | Select-Object -First 1
        $store.Add($certificate)
        Write-Output "$thumbprint;imported"
    }
}
finally {
    $store.Close()
}
