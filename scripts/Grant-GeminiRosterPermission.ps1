<#
.SYNOPSIS
    Lets a tenant's Meterist service account read the Gemini Enterprise licence roster
    (who holds a Gemini licence), by creating a one-permission custom role in the Google
    Cloud project that owns the Gemini Enterprise app and binding the service account to it.

.DESCRIPTION
    The roster calls Discovery Engine's userLicenses.list, which needs the single permission
    discoveryengine.userStores.listUserLicenses. Google ships no read-only role that contains
    it (only admin and editor roles do), so this creates a custom role with just that
    permission and binds the service account to it, instead of granting an admin role.

    It is safe to run twice: an existing role is reused and a binding that is already there
    is left as it is. IAM changes can take a couple of minutes to apply.

    This changes IAM in the Google project, so it must run as a Google account that may create
    roles and edit the project's IAM policy (for example a project Owner), which is usually
    not the account Meterist itself uses. Use -Account to say which one. Use -DryRun to see
    the gcloud commands without running anything. Needs the gcloud CLI (not needed for -DryRun).

    The service account is read from the tenant's Meterist credential file (the JSON you give
    to `credentials set`) or given directly. Only its client_email is read; the key is never
    printed.

    Afterwards, check it with:
      dotnet run --project src/Meterist.Cli -- roster snapshot --tenant <tenant> --vendor gemini-enterprise --dry-run

.PARAMETER Project
    The Google Cloud project that owns the Gemini Enterprise app (the credential's
    DiscoveryEngineProjectId). Required.

.PARAMETER CredentialFile
    The tenant's Gemini credential JSON, to read the service account's email from.
    Give this or -ServiceAccount.

.PARAMETER ServiceAccount
    The service account's email, for example name@project.iam.gserviceaccount.com.

.PARAMETER Account
    The gcloud account to run as (it is passed to every gcloud call as --account). Defaults to
    gcloud's active account.

.PARAMETER RoleId
    The custom role's id. Defaults to meteristLicenceRosterReader.

.PARAMETER Remove
    Remove the service account's binding to the role instead of adding it. The role itself is
    left in place.

.PARAMETER DryRun
    Print the gcloud commands and run nothing.

.EXAMPLE
    ./Grant-GeminiRosterPermission.ps1 -Project my-gemini-project -CredentialFile .\env\my-tenant-gemini-credentials.json -Account admin@example.com

.EXAMPLE
    ./Grant-GeminiRosterPermission.ps1 -Project my-gemini-project -ServiceAccount meterist@my-gemini-project.iam.gserviceaccount.com -DryRun
#>
param(
    [Parameter(Mandatory)][string]$Project,
    [string]$CredentialFile,
    [string]$ServiceAccount,
    [string]$Account,
    [string]$RoleId = "meteristLicenceRosterReader",
    [switch]$Remove,
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"
$permission = "discoveryengine.userStores.listUserLicenses"

function Stop-Script([string]$message) {
    Write-Host $message -ForegroundColor Red
    exit 1
}

# These values go into gcloud arguments, so each is checked against what Google allows before it is used.
if ($Project -notmatch '^[a-z][a-z0-9-]{4,28}[a-z0-9]$') { Stop-Script "-Project '$Project' is not a Google Cloud project id (6 to 30 lowercase letters, digits and hyphens, starting with a letter)." }
if ($RoleId -notmatch '^[A-Za-z0-9_.]{3,64}$') { Stop-Script "-RoleId '$RoleId' is not a valid role id (3 to 64 letters, digits, underscores and dots)." }
if ($Account -and $Account -notmatch '^[^\s@]+@[^\s@]+$') { Stop-Script "-Account '$Account' is not an email address." }

if (-not $ServiceAccount) {
    if (-not $CredentialFile) { Stop-Script "Give -ServiceAccount, or -CredentialFile to read it from." }
    if (-not (Test-Path -LiteralPath $CredentialFile)) { Stop-Script "Credential file '$CredentialFile' was not found." }
    try {
        $credential = Get-Content -Raw -LiteralPath $CredentialFile | ConvertFrom-Json
        $ServiceAccount = ($credential.ServiceAccountJson | ConvertFrom-Json).client_email
    }
    catch {
        Stop-Script "Could not read a service account email from '$CredentialFile'. It should be the Meterist Gemini credential JSON, whose ServiceAccountJson holds the downloaded key file's text."
    }
}

if ($ServiceAccount -notmatch '^[A-Za-z0-9._-]+@[A-Za-z0-9.-]+\.gserviceaccount\.com$') {
    Stop-Script "'$ServiceAccount' does not look like a service account email (name@project.iam.gserviceaccount.com)."
}

$role = "projects/$Project/roles/$RoleId"
$member = "serviceAccount:$ServiceAccount"
$accountArgs = if ($Account) { @("--account=$Account") } else { @() }

function Invoke-Gcloud([string[]]$GcloudArgs, [switch]$AllowFailure) {
    $shown = "gcloud " + ($GcloudArgs -join " ")
    if ($DryRun) {
        Write-Host "[dry run] $shown"
        return $true
    }

    Write-Host "> $shown"
    # Out-Host / Out-Null keep gcloud's output out of this function's return value, which is only the true or false below.
    if ($AllowFailure) { & gcloud @GcloudArgs 2>$null | Out-Null } else { & gcloud @GcloudArgs | Out-Host }
    if ($LASTEXITCODE -ne 0) {
        if ($AllowFailure) { return $false }
        Stop-Script "gcloud failed (exit code $LASTEXITCODE). Check that the account used may create roles and edit IAM in project '$Project'."
    }

    return $true
}

if ($DryRun) { Write-Host "(Dry run: a real run first checks whether the role exists, and skips the create step if it does.)`n" }

if (-not $DryRun -and -not (Get-Command gcloud -ErrorAction SilentlyContinue)) {
    Stop-Script "The gcloud CLI was not found on the path. Install it, or run this from Cloud Shell, or use -DryRun to see the commands."
}

Write-Host ("Project: {0}`nService account: {1}`nRole: {2}`nRunning as: {3}`n" -f $Project, $ServiceAccount, $role, ($(if ($Account) { $Account } else { "gcloud's active account" })))

if ($Remove) {
    Invoke-Gcloud (@("projects", "remove-iam-policy-binding", $Project) + $accountArgs + @("--member=$member", "--role=$role", "--condition=None", "--format=value(etag)")) | Out-Null
    Write-Host "`nRemoved the binding. The role '$RoleId' is still in the project; delete it with: gcloud iam roles delete $RoleId --project=$Project"
    exit 0
}

# Create the role only when it is not already there, so a second run does not fail on "already exists".
$exists = $false
if (-not $DryRun) {
    $exists = Invoke-Gcloud (@("iam", "roles", "describe", $RoleId, "--project=$Project") + $accountArgs + @("--format=value(name)")) -AllowFailure
}

if ($exists) {
    Write-Host "The role already exists; reusing it."
}
else {
    Invoke-Gcloud (@("iam", "roles", "create", $RoleId, "--project=$Project") + $accountArgs + @(
        "--title=Meterist licence roster reader", "--description=List Gemini Enterprise user licences (read-only)", "--permissions=$permission", "--stage=GA")) | Out-Null
}

Invoke-Gcloud (@("projects", "add-iam-policy-binding", $Project) + $accountArgs + @("--member=$member", "--role=$role", "--condition=None", "--format=value(etag)")) | Out-Null

Write-Host "`nDone. IAM can take a couple of minutes to apply. Then check it with:"
Write-Host "  dotnet run --project src/Meterist.Cli -- roster snapshot --tenant <tenant> --vendor gemini-enterprise --dry-run"
