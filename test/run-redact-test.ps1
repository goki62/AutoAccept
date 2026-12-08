# Checks src\Engine\Secrets.cs: secrets in commands become [hidden] before anything is saved, and ordinary
# commands are left alone. Loads that one file with Add-Type; no build or running app needed.
#   powershell -ExecutionPolicy Bypass -File test\run-redact-test.ps1
$ErrorActionPreference = 'Stop'
$src = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Engine\Secrets.cs'
Add-Type -TypeDefinition ([IO.File]::ReadAllText($src))

# input  ->  expected output   (single quotes: nothing is expanded)
$cases = @(
    @('$env:OPENAI_API_KEY="sk-proj-abcdefghijklmnopqrstuvwx"; npm test',
      '$env:OPENAI_API_KEY=[hidden]; npm test'),
    @('export GITHUB_TOKEN=github_pat_11ABCDEFG0123456789_abcdefghijklmnopqrstuvwxyz && gh repo list',
      'export GITHUB_TOKEN=[hidden] && gh repo list'),
    @('curl -H "Authorization: Bearer abc123def456ghi789" https://api.example.com/v1/items',
      'curl -H "Authorization: [hidden]" https://api.example.com/v1/items'),
    @('curl -H "authorization: Basic dXNlcjpwYXNzd29yZA==" https://api.example.com',
      'curl -H "authorization: [hidden]" https://api.example.com'),
    @('git clone https://x-access-token:ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123@github.com/example/repo.git',
      'git clone https://x-access-token:[hidden]@github.com/example/repo.git'),
    @('psql "postgresql://app:Pa55word@db.example.com:5432/shop"',
      'psql "postgresql://app:[hidden]@db.example.com:5432/shop"'),
    @('docker login -u admin --password s3cr3tP@ss registry.example.com',
      'docker login -u admin --password [hidden] registry.example.com'),
    @('Connect-Thing -Token abc123 -Verbose',
      'Connect-Thing -Token [hidden] -Verbose'),
    @('Invoke-RestMethod -Uri "https://example.com/api?user=1&access_token=abcdef123456" -Method Get',
      'Invoke-RestMethod -Uri "https://example.com/api?user=1&access_token=[hidden]" -Method Get'),
    @('$pw = ConvertTo-SecureString "Hunter2!" -AsPlainText -Force',
      '$pw = ConvertTo-SecureString [hidden] -AsPlainText -Force'),
    @('dotnet ef database update --connection "Server=.;Database=Shop;User Id=sa;Password=Str0ng!Pass;"',
      'dotnet ef database update --connection "Server=.;Database=Shop;User Id=sa;Password=[hidden];"'),
    @('az storage blob list --connection-string "DefaultEndpointsProtocol=https;AccountName=demo;AccountKey=q1w2e3r4t5y6==;"',
      'az storage blob list --connection-string "DefaultEndpointsProtocol=https;AccountName=demo;AccountKey=[hidden];"'),
    @('aws configure set aws_access_key_id AKIAABCDEFGHIJKLMNOP',
      'aws configure set aws_access_key_id [hidden]'),
    @('curl -d ''{"username":"bob","password":"hunter2"}'' https://example.com/login',
      'curl -d ''{"username":"bob","password":[hidden]}'' https://example.com/login'),
    @('curl -u admin:hunter2 https://example.com',
      'curl -u admin:[hidden] https://example.com'),
    @('curl -H "X-Auth: eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U" https://x.example',
      'curl -H "X-Auth: [hidden]" https://x.example'),
    @('echo "-----BEGIN OPENSSH PRIVATE KEY----- b3BlbnNzaC1rZXk -----END OPENSSH PRIVATE KEY-----" > id_test',
      'echo "[hidden]" > id_test'),
    @('set DB_PASSWORD=abc&& npm start',
      'set DB_PASSWORD=[hidden]&& npm start'),
    @('Chat confirmation required: Run `pwsh` command?: $env:SLACK_TOKEN = ''xoxb-1234567890-abcdefghij''; node bot.js',
      'Chat confirmation required: Run `pwsh` command?: $env:SLACK_TOKEN = [hidden]; node bot.js'),

    # ordinary commands: unchanged
    @('npm run lint', 'npm run lint'),
    @('git status', 'git status'),
    @('Get-ChildItem -Path . -Recurse -Filter *.ts', 'Get-ChildItem -Path . -Recurse -Filter *.ts'),
    @('git commit -m "Fix token refresh: retry on 401"', 'git commit -m "Fix token refresh: retry on 401"'),
    @('git log --author="Goki" -5', 'git log --author="Goki" -5'),
    @('mkdir -p src/token-utils', 'mkdir -p src/token-utils'),
    @('npm install jsonwebtoken', 'npm install jsonwebtoken'),
    @('node scripts/count-tokens.js --max-tokens 4096', 'node scripts/count-tokens.js --max-tokens 4096'),
    @('gh auth login --with-token < token.txt', 'gh auth login --with-token < token.txt'),
    @('Get-Content .\secrets.json | ConvertFrom-Json', 'Get-Content .\secrets.json | ConvertFrom-Json'),
    @('git log -1 --format=%H 3f2a9c1e8b7d6a5f4e3d2c1b0a9f8e7d6c5b4a39', 'git log -1 --format=%H 3f2a9c1e8b7d6a5f4e3d2c1b0a9f8e7d6c5b4a39'),
    @('Chat confirmation required: Run `pwsh` command?: npm run test -- --watch=false',
      'Chat confirmation required: Run `pwsh` command?: npm run test -- --watch=false')
)

$fail = 0
foreach ($c in $cases) {
    $in = $c[0]; $want = $c[1]
    $got = [AutoAccept.Secrets]::Hide($in)
    $again = [AutoAccept.Secrets]::Hide($got)
    if ($got -ceq $want -and $again -ceq $got) { "ok    $want" }
    else {
        $fail++
        "FAIL  in:    $in"
        "      want:  $want"
        "      got:   $got"
        if ($again -cne $got) { "      twice: $again" }
    }
}
""
if ($fail -eq 0) { "PASSED: $($cases.Count) cases"; exit 0 } else { "FAILED: $fail of $($cases.Count) cases"; exit 1 }
