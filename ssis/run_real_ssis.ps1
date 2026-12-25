<#
Builds the SSIS project, runs its five packages with dtexec, and deploys it to the SSIS catalog.
Run it in an administrator PowerShell on Windows with SQL Server 2022 Developer (Database Engine
and Integration Services).

    powershell -ExecutionPolicy Bypass -File ssis\run_real_ssis.ps1 -Step Build
    powershell -ExecutionPolicy Bypass -File ssis\run_real_ssis.ps1 -Step Run -BatchId 20240603000000
    powershell -ExecutionPolicy Bypass -File ssis\run_real_ssis.ps1 -Step Deploy
#>
param(
    [Parameter(Mandatory)][ValidateSet('Database', 'Build', 'Run', 'Deploy')][string]$Step,
    [string]$Landing = (Join-Path $PSScriptRoot '..\data\landing'),
    [string]$Server = 'localhost',
    [long]$BatchId = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Landing = (Resolve-Path $Landing).Path
$ispac = Join-Path $PSScriptRoot 'RetailMart.ispac'
$oledb = "Provider=MSOLEDBSQL;Data Source=$Server;Initial Catalog=RetailMart;Integrated Security=SSPI;"
$order = 'LoadStores', 'LoadProductsRest', 'LoadSalesCsv', 'LoadDimensions', 'LoadFactSales'

function Invoke-Sql([string]$Text, [string]$Database = 'master') {
    $connection = New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=$Database;Integrated Security=SSPI"
    $connection.Open()
    try {
        foreach ($batch in [regex]::Split($Text, '(?im)^\s*GO\s*(?:--.*)?$')) {
            if (-not $batch.Trim()) { continue }
            $command = $connection.CreateCommand()
            $command.CommandText = $batch
            $command.CommandTimeout = 0
            $table = New-Object System.Data.DataTable
            $table.Load($command.ExecuteReader())
            $table.Rows
        }
    }
    finally { $connection.Close() }
}

function Find-Assembly([string]$Name) {
    $file = Get-ChildItem "$env:windir\Microsoft.NET\assembly", "$env:windir\assembly", "$env:ProgramFiles\Microsoft SQL Server\160" `
        -Recurse -Filter "$Name.dll" -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch 'GAC_32|NativeImages' } | Sort-Object { $_.FullName -match '16\.0' } -Descending | Select-Object -First 1
    if (-not $file) { throw "$Name.dll was not found. Is Integration Services installed?" }
    $file.FullName
}

switch ($Step) {
    'Database' {
        $files = Get-ChildItem "$root\sql\ddl\*.sql", "$root\sql\procs\*.sql", "$root\sql\checks\*.sql"
        $text = ($files | ForEach-Object { Get-Content $_ -Raw -Encoding UTF8 }) -join "`nGO`n"
        Invoke-Sql ($text + "`nGO`nEXEC dw.sp_populate_dim_date") | Out-Null
        'The RetailMart schema is up to date'
    }
    'Build' {
        $exe = Join-Path $env:TEMP 'BuildPackages.exe'
        $references = 'Microsoft.SqlServer.ManagedDTS', 'Microsoft.SqlServer.DTSPipelineWrap', 'Microsoft.SqlServer.DTSRuntimeWrap' |
            ForEach-Object { '/reference:' + (Find-Assembly $_) }
        & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /platform:x64 "/out:$exe" $references "$PSScriptRoot\build\BuildPackages.cs"
        if ($LASTEXITCODE) { throw 'compilation failed' }
        New-Item -ItemType Directory -Force "$PSScriptRoot\packages" | Out-Null
        & $exe $oledb $Landing $PSScriptRoot
        if ($LASTEXITCODE) { throw 'a package is not valid' }
    }
    'Run' {
        $dtexec = "$env:ProgramFiles\Microsoft SQL Server\160\DTS\Binn\DTExec.exe"
        foreach ($package in $order) {
            $watch = [Diagnostics.Stopwatch]::StartNew()
            $log = & $dtexec /Project $ispac /Package "$package.dtsx" /Reporting EW `
                /Set "\Package.Variables[`$Project::BatchId];$BatchId" /Set "\Package.Variables[`$Project::LandingPath];$Landing"
            '{0}: exit {1}, {2:n1} s' -f $package, $LASTEXITCODE, $watch.Elapsed.TotalSeconds
            if ($LASTEXITCODE) { $log; throw "$package failed" }
        }
    }
    'Deploy' {
        # The catalog needs CLR. The generated password encrypts its keys and isn't stored: this is a test server.
        Invoke-Sql "EXEC sp_configure 'show advanced options', 1; RECONFIGURE; EXEC sp_configure 'clr enabled', 1; RECONFIGURE;" | Out-Null
        [void][Reflection.Assembly]::LoadFrom((Find-Assembly 'Microsoft.SqlServer.Management.IntegrationServices'))
        $connection = New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=master;Integrated Security=SSPI"
        $ssis = New-Object Microsoft.SqlServer.Management.IntegrationServices.IntegrationServices $connection
        $catalog = $ssis.Catalogs['SSISDB']
        if (-not $catalog) {
            $catalog = New-Object Microsoft.SqlServer.Management.IntegrationServices.Catalog($ssis, 'SSISDB', ([guid]::NewGuid().ToString() + 'aA1!'))
            $catalog.Create()
        }
        $folder = $catalog.Folders['RetailMart']
        if (-not $folder) {
            $folder = New-Object Microsoft.SqlServer.Management.IntegrationServices.CatalogFolder($catalog, 'RetailMart', 'Retail warehouse')
            $folder.Create()
        }
        $operation = $folder.DeployProject('RetailMart', [IO.File]::ReadAllBytes($ispac))
        "deployment: $($operation.Status)"
        $setup = Get-Content "$PSScriptRoot\catalog.sql" -Raw -Encoding UTF8
        Invoke-Sql ($setup.Replace('{landing}', $Landing.Replace("'", "''")).Replace('{connection}', $oledb))
    }
}
