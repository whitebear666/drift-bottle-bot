$ErrorActionPreference = 'Stop'
$securePassword = Read-Host 'New administrator password' -AsSecureString
$pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($securePassword)
try {
    $password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
    if ($password.Length -lt 16) { throw 'Use at least 16 characters for the administrator password.' }
    $salt = [byte[]]::new(16)
    [Security.Cryptography.RandomNumberGenerator]::Fill($salt)
    $iterations = 600000
    $hash = [Security.Cryptography.Rfc2898DeriveBytes]::Pbkdf2(
        $password, $salt, $iterations, [Security.Cryptography.HashAlgorithmName]::SHA256, 32)
    'pbkdf2-sha256${0}${1}${2}' -f $iterations, [Convert]::ToBase64String($salt), [Convert]::ToBase64String($hash)
}
finally {
    if ($null -ne $password) { $password = $null }
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
    $securePassword.Dispose()
}
