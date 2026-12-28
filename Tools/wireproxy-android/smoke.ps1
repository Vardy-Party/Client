#Requires -Version 7
<#
.SYNOPSIS
  Runs a built wireproxy against a tunnel on this machine and checks that it
  says why it could not open a host (local-service#49), and that it writes the
  refusal of an unknown request method that the Client waits for (Client#430).

.DESCRIPTION
  Two copies of the program form a WireGuard tunnel over 127.0.0.1: nothing
  leaves the machine. One serves nothing inside the tunnel, so a connection to
  it is refused and a name lookup through it fails. The keys are the published
  example keys of RFC 7748 section 6.1, so there is no secret here.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$WireProxy
)

$ErrorActionPreference = "Stop"

function ConvertTo-Key([string]$Hex) {
    return [Convert]::ToBase64String([Convert]::FromHexString($Hex))
}

function Get-FreePort([System.Net.Sockets.SocketType]$Type, [System.Net.Sockets.ProtocolType]$Protocol) {
    $socket = [System.Net.Sockets.Socket]::new([System.Net.Sockets.AddressFamily]::InterNetwork, $Type, $Protocol)
    try {
        $socket.Bind([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
        return $socket.LocalEndPoint.Port
    }
    finally {
        $socket.Dispose()
    }
}

function Get-ConnectAnswer([int]$Port, [string]$Authority) {
    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $client.Connect("127.0.0.1", $Port)
        $stream = $client.GetStream()
        $stream.ReadTimeout = 60000
        $request = [System.Text.Encoding]::ASCII.GetBytes("CONNECT $Authority HTTP/1.1`r`nHost: $Authority`r`n`r`n")
        $stream.Write($request, 0, $request.Length)
        return [System.IO.StreamReader]::new($stream).ReadToEnd()
    }
    finally {
        $client.Dispose()
    }
}

$alicePrivate = ConvertTo-Key "77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a"
$alicePublic = ConvertTo-Key "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a"
$bobPrivate = ConvertTo-Key "5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb"
$bobPublic = ConvertTo-Key "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f"

$tunnelPort = Get-FreePort Dgram Udp
$farPort = Get-FreePort Stream Tcp
$nearPort = Get-FreePort Stream Tcp

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("vardyparty-wireproxy-smoke-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $work | Out-Null
$processes = @()
try {
    Set-Content -LiteralPath (Join-Path $work "far.conf") -Value @"
[Interface]
PrivateKey = $alicePrivate
Address = 10.66.0.1/32
ListenPort = $tunnelPort

[Peer]
PublicKey = $bobPublic
AllowedIPs = 10.66.0.2/32

[http]
BindAddress = 127.0.0.1:$farPort
"@

    Set-Content -LiteralPath (Join-Path $work "near.conf") -Value @"
[Interface]
PrivateKey = $bobPrivate
Address = 10.66.0.2/32
DNS = 10.66.0.1

[Peer]
PublicKey = $alicePublic
Endpoint = 127.0.0.1:$tunnelPort
AllowedIPs = 10.66.0.0/24

[http]
BindAddress = 127.0.0.1:$nearPort
"@

    foreach ($name in "far", "near") {
        $processes += Start-Process -FilePath $WireProxy -ArgumentList "-c", "`"$(Join-Path $work "$name.conf")`"" -PassThru `
            -RedirectStandardOutput (Join-Path $work "$name.out") -RedirectStandardError (Join-Path $work "$name.err")
    }

    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ($true) {
        try {
            [System.Net.Sockets.TcpClient]::new("127.0.0.1", $nearPort).Dispose()
            break
        }
        catch {
            if ([DateTime]::UtcNow -gt $deadline) { throw "wireproxy did not start listening" }
            Start-Sleep -Milliseconds 200
        }
    }

    $cases = [ordered]@{
        "10.66.0.1:9"        = "refused"
        "stream.invalid:443" = "dns"
    }
    foreach ($authority in $cases.Keys) {
        $answer = Get-ConnectAnswer $nearPort $authority
        $expected = "X-Vardy-Open-Failed: $($cases[$authority])"
        if (-not $answer.StartsWith("HTTP/1.1 502 ") -or -not $answer.Contains("$expected`r`n")) {
            throw "CONNECT $authority answered '$answer', expected 502 with '$expected'"
        }

        Write-Host "OK $authority -> $($cases[$authority])"
    }

    # WireProxyHost counts a start as ready only when stderr has this line.
    $method = "VARDYREADY" + [guid]::NewGuid().ToString("N")
    $client = [System.Net.Sockets.TcpClient]::new("127.0.0.1", $nearPort)
    try {
        $stream = $client.GetStream()
        $stream.ReadTimeout = 10000
        $request = [System.Text.Encoding]::ASCII.GetBytes("$method / HTTP/1.1`r`nHost: 127.0.0.1`r`n`r`n")
        $stream.Write($request, 0, $request.Length)
        # The program leaves this connection open, so read its answer once rather than to the end.
        $null = $stream.Read([byte[]]::new(64), 0, 64)

        $line = "unsupported protocol: $method"
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        while (-not ([string](Get-Content -LiteralPath (Join-Path $work "near.err") -Raw)).Contains($line)) {
            if ([DateTime]::UtcNow -gt $deadline) { throw "wireproxy did not write '$line' to stderr" }
            Start-Sleep -Milliseconds 200
        }

        Write-Host "OK unknown method -> '$line'"
    }
    finally {
        $client.Dispose()
    }
}
finally {
    foreach ($process in $processes) {
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        $process.WaitForExit(5000) | Out-Null
    }
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
