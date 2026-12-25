# Runs a JSON list of TMSL commands and DAX queries on a local Analysis Services server.
# Prints the rows of each DAX query as JSON.
param([Parameter(Mandatory)][string]$File, [string]$Server = 'localhost')
$ErrorActionPreference = 'Stop'
$client = Get-ChildItem "$env:windir\Microsoft.NET\assembly\GAC_MSIL\Microsoft.AnalysisServices.AdomdClient" -Recurse -Filter *.dll | Select-Object -Last 1
Add-Type -Path $client.FullName
$connection = New-Object Microsoft.AnalysisServices.AdomdClient.AdomdConnection "Data Source=$Server"
$connection.Open()
$results = foreach ($text in (Get-Content $File -Raw -Encoding UTF8 | ConvertFrom-Json)) {
    $command = $connection.CreateCommand()
    $command.CommandText = $text
    if ($text -notmatch '^\s*EVALUATE') { [void]$command.ExecuteNonQuery(); $connection.ChangeDatabase('RetailMart'); continue }
    $reader = $command.ExecuteReader()
    while ($reader.Read()) {
        $row = [ordered]@{}
        for ($i = 0; $i -lt $reader.FieldCount; $i++) {
            $row[$reader.GetName($i)] = if ($reader.IsDBNull($i)) { $null } else { [double]$reader.GetValue($i) }
        }
        [pscustomobject]$row
    }
    $reader.Close()
}
$connection.Close()
ConvertTo-Json @($results) -Depth 3
