# Signs the locally built API files so Windows Smart App Control lets them load.
# Uses the self-signed certificate "CN=SupermarketErp Local Dev Signing" from the
# current user's certificate store. If that certificate is missing, nothing is signed.
param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Files)

$subject = 'CN=SupermarketErp Local Dev Signing'
$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
    Where-Object { $_.Subject -eq $subject -and $_.NotAfter -gt (Get-Date) } |
    Sort-Object NotAfter -Descending | Select-Object -First 1

if (-not $cert) {
    Write-Host "Dev signing skipped: no '$subject' certificate in CurrentUser\My."
    exit 0
}

foreach ($file in $Files) {
    if (-not (Test-Path $file)) { continue }
    # The certificate is self-signed, so the status is not 'Valid', but the signature is still written.
    $result = Set-AuthenticodeSignature -FilePath $file -Certificate $cert -HashAlgorithm SHA256
    if (-not $result.SignerCertificate) {
        Write-Host "Dev signing failed for ${file}: $($result.StatusMessage)"
        exit 1
    }
    Write-Host "Dev-signed $file"
}
