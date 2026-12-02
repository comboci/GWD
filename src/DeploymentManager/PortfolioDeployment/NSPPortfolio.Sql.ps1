# Windows SQL administration, local instance only. Never accept a database parameter.
function Assert-NspLocalSql([string]$Instance) {
    $pattern='^(localhost|\.|\(local\)|'+[regex]::Escape($env:COMPUTERNAME)+')(\\[A-Za-z0-9_]+)?$'
    if ($Instance -notmatch $pattern) { throw 'Only the explicitly selected local SQL instance is supported.' }
}
function Open-NspSql([string]$Instance,[string]$Database='master') {
    Assert-NspLocalSql $Instance
    if ($Database -ne 'master' -and $Database -ne 'NSPPortfolio' -and $Database -notmatch '^NSPPortfolio_Restore_[a-f0-9]{12}$') {
        throw 'Database is outside the allowed Portfolio scope.'
    }
    $builder=[System.Data.SqlClient.SqlConnectionStringBuilder]::new()
    # SqlConnectionStringBuilder implements IDictionary. PowerShell's member
    # adapter can treat property aliases as unsupported connection keywords.
    $builder['Data Source']=$Instance;$builder['Initial Catalog']=$Database;$builder['Integrated Security']=$true
    $builder['Encrypt']=$true;$builder['TrustServerCertificate']=$false;$builder['Connect Timeout']=8
    $db=[System.Data.SqlClient.SqlConnection]::new($builder.psbase.ConnectionString)
    $db.Open();return $db
}
function Invoke-NspSql($Connection,[string]$Sql,[hashtable]$Parameters=@{},[int]$Timeout=120) {
    $cmd=$Connection.CreateCommand()
    try {
        $cmd.CommandText=$Sql;$cmd.CommandTimeout=$Timeout
        foreach ($key in $Parameters.Keys) { [void]$cmd.Parameters.AddWithValue($key,$Parameters[$key]) }
        [void]$cmd.ExecuteNonQuery()
    } finally { $cmd.Dispose() }
}
function Get-NspSqlTable($Connection,[string]$Sql,[hashtable]$Parameters=@{},[int]$Timeout=120) {
    $cmd=$Connection.CreateCommand()
    try {
        $cmd.CommandText=$Sql;$cmd.CommandTimeout=$Timeout
        foreach ($key in $Parameters.Keys) { [void]$cmd.Parameters.AddWithValue($key,$Parameters[$key]) }
        $r=$cmd.ExecuteReader()
        try {
            $table=[Data.DataTable]::new()
            $table.Load($r)
            return ,$table
        } finally { $r.Dispose() }
    } finally { $cmd.Dispose() }
}
function Assert-NspSchema($Connection,[string]$Expected='NSPPortfolio') {
    if ($Connection.Database -cne $Expected) { throw 'Unexpected SQL database.' }
    $t=Get-NspSqlTable $Connection "SELECT MAX([Version]) AS SchemaVersion FROM dbo.PB_Schema;"
    if ($t.Rows.Count -ne 1 -or $t.Rows[0].SchemaVersion -ne 3) { throw 'Expected SQL Schema 3.' }
}
function Quote-NspSqlString([string]$Value) { return "N'"+$Value.Replace("'","''")+"'" }

function Grant-NspSqlServiceDirectory([string]$Instance,[string]$Folder) {
    Assert-NspLocalSql $Instance
    $parts=$Instance.Split('\')
    $service=if($parts.Length -eq 1){'MSSQLSERVER'}else{'MSSQL$'+$parts[1]}
    if(-not(Get-Service -Name $service -ErrorAction SilentlyContinue)){throw 'Selected local SQL service not found.'}
    $account='NT SERVICE\'+$service
    $sid=([Security.Principal.NTAccount]::new($account)).Translate([Security.Principal.SecurityIdentifier]).Value
    $safe=Get-SafeLocalPath $Folder
    & icacls.exe $safe /grant ('*'+$sid+':(OI)(CI)M') | Out-Null
    if($LASTEXITCODE -ne 0){throw 'Could not grant the local SQL service SID access to the dedicated backup/restore directory.'}
}
