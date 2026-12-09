param(
    [ValidatePattern('^trustsim_[a-z0-9_]+$')][string]$SourceDatabase = 'trustsim_db',
    [ValidatePattern('^trustsim_demo_[a-z0-9_]+$')][string]$TargetDatabase = 'trustsim_demo_recording'
)
$ErrorActionPreference = 'Stop'

# Compare business values, including review dates. The target's audit interceptor
# deliberately records a new import creation/update date and actor.
foreach ($table in @('identity_verifications', 'sim_numbers', 'sim_ownerships', 'sim_verifications', 'sim_category_mappings')) {
    $query = "SELECT (to_jsonb(t) - ARRAY['created_date','created_by','updated_date','updated_by'])::text FROM $table t ORDER BY id"
    if ($table -eq 'sim_category_mappings') {
        # Classification can recreate a mapping with a new ID; its unique key is the SIM/category pair.
        $query = "SELECT ((to_jsonb(t) - ARRAY['created_date','created_by','updated_date','updated_by','id']) || jsonb_build_object('id',t.sim_number_id::text || ':' || t.sim_category_id::text))::text FROM $table t ORDER BY sim_number_id,sim_category_id"
    }
    $sourceRows = @(docker exec trustsim-postgres psql -U postgres -d $SourceDatabase -At -c $query)
    if ($LASTEXITCODE -ne 0) { throw "Cannot read source $table" }
    $targetRows = @(docker exec trustsim-postgres psql -U postgres -d $TargetDatabase -At -c $query)
    if ($LASTEXITCODE -ne 0) { throw "Cannot read target $table" }
    $targetById = @{}
    foreach ($row in $targetRows) {
        $targetById[($row | ConvertFrom-Json).id] = $row
    }
    $mismatches = 0
    foreach ($row in $sourceRows) {
        $recordId = ($row | ConvertFrom-Json).id
        if ($targetById[$recordId] -cne $row) { $mismatches++ }
    }
    Write-Output "$table : source=$($sourceRows.Count), mismatches=$mismatches"
    if ($mismatches -gt 0) { throw "Legacy $table differs from demo; check foreign-key mappings or subsequent demo edits." }
}
