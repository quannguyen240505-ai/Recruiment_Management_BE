param(
    [string]$ApiRoot = 'https://localhost:7080/api',
    [string]$CandidateUsername = 'candidate_cv_test01',
    [string]$RecruiterUsername = ''
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$ApiRoot = $ApiRoot.TrimEnd('/')

function Read-PasswordPlain([string]$Prompt) {
    $secure = Read-Host $Prompt -AsSecureString
    $ptr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { return [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) }
    finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}

function SignIn([string]$Username, [string]$Role) {
    $password = Read-PasswordPlain "Enter LOCAL TEST password for $Role ($Username)"
    try {
        $body = @{ username = $Username; password = $password } | ConvertTo-Json -Compress
        return Invoke-RestMethod -Uri "$ApiRoot/auth/login" -Method Post -ContentType 'application/json' -Body $body
    }
    finally {
        Remove-Variable body, password -ErrorAction SilentlyContinue
    }
}

function New-PostMessage([string]$Url, [string]$Body) {
    $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, $Url)
    $req.Content = [System.Net.Http.StringContent]::new($Body, [System.Text.Encoding]::UTF8, 'application/json')
    return $req
}

function Assert-Status([bool]$Success, [string]$Label) {
    if (-not $Success) { throw "[FAIL] $Label" }
    Write-Host "[PASS] $Label"
}

Write-Host '[WARN] This is a DEV integration test. It creates one real Application on an unapplied OPEN Job.'
Write-Host "[INFO] API: $ApiRoot"
$login = SignIn $CandidateUsername 'Candidate'
if ($login.role -ne 'CANDIDATE' -or [string]::IsNullOrWhiteSpace($login.accessToken)) {
    throw 'Selected account is not a Candidate or login did not return a token.'
}
$headers = @{ Authorization = "Bearer $($login.accessToken)" }
$cvs = @(Invoke-RestMethod -Uri "$ApiRoot/cvs" -Headers $headers -Method Get)
$mine = @(Invoke-RestMethod -Uri "$ApiRoot/applications" -Headers $headers -Method Get)
$jobSearch = Invoke-RestMethod -Uri "$ApiRoot/Jobs?page=0&size=100" -Method Get
$available = @($jobSearch.items | Where-Object {
    $id = $_.jobId
    -not @($mine | Where-Object { $_.jobId -eq $id }).Count
})
if ($cvs.Count -eq 0) { throw 'Candidate has no CV. Upload one before running integration tests.' }
if ($available.Count -eq 0) { throw 'No unapplied OPEN Job was found. Add one test Job before running.' }
$cvId = [string]$cvs[0].cvId
$jobId = [string]$available[0].jobId
Write-Host "[INFO] Concurrent request target: $($available[0].title) ($jobId)"

$http = [System.Net.Http.HttpClient]::new()
$guest = [System.Net.Http.HttpClient]::new()
try {
    $http.Timeout = [TimeSpan]::FromSeconds(30)
    $http.DefaultRequestHeaders.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', [string]$login.accessToken)
    $json = @{ jobId = $jobId; cvId = $cvId } | ConvertTo-Json -Compress

    # Backend policy must protect both read and write endpoints.
    $guestGet = $guest.GetAsync("$ApiRoot/applications").GetAwaiter().GetResult()
    try { Assert-Status ([int]$guestGet.StatusCode -eq 401) 'Guest GET /applications returns 401' }
    finally { $guestGet.Dispose() }

    $guestReq = New-PostMessage "$ApiRoot/applications" $json
    try {
        $guestPost = $guest.SendAsync($guestReq).GetAwaiter().GetResult()
        try { Assert-Status ([int]$guestPost.StatusCode -eq 401) 'Guest POST /applications returns 401' }
        finally { $guestPost.Dispose() }
    }
    finally { $guestReq.Dispose() }

    # This probes a true concurrency race over HTTP against SQL Server.
    $r1 = New-PostMessage "$ApiRoot/applications" $json
    $r2 = New-PostMessage "$ApiRoot/applications" $json
    try {
        $t1 = $http.SendAsync($r1)
        $t2 = $http.SendAsync($r2)
        [System.Threading.Tasks.Task]::WaitAll([System.Threading.Tasks.Task[]]@($t1, $t2))
        $response1 = $t1.Result
        $response2 = $t2.Result
        try {
            $codes = @([int]$response1.StatusCode, [int]$response2.StatusCode) | Sort-Object
            Write-Host "[INFO] Concurrent POST HTTP statuses: $($codes -join ', ')"
            Assert-Status (($codes -join ',') -eq '201,409') 'Concurrent submissions produce exactly 201 + 409'
        }
        finally { $response1.Dispose(); $response2.Dispose() }
    }
    finally { $r1.Dispose(); $r2.Dispose() }

    $after = @(Invoke-RestMethod -Uri "$ApiRoot/applications" -Headers $headers -Method Get)
    $count = @($after | Where-Object { $_.jobId -eq $jobId }).Count
    Assert-Status ($count -eq 1) 'Exactly one persisted Application for this Candidate+Job'

    if ($available.Count -gt 1) {
        $otherId = [string]$available[1].jobId
        $invalid = @{ jobId = $otherId; cvId = 'SCRUM179_NON_EXISTENT_CV' } | ConvertTo-Json -Compress
        $badReq = New-PostMessage "$ApiRoot/applications" $invalid
        try {
            $badResponse = $http.SendAsync($badReq).GetAwaiter().GetResult()
            try { Assert-Status ([int]$badResponse.StatusCode -eq 404) 'Missing CV rejected with 404' }
            finally { $badResponse.Dispose() }
        }
        finally { $badReq.Dispose() }
        $verify = @(Invoke-RestMethod -Uri "$ApiRoot/applications" -Headers $headers -Method Get)
        Assert-Status (@($verify | Where-Object { $_.jobId -eq $otherId }).Count -eq 0) 'Invalid CV did not create a partial Application'
    }

    if (-not [string]::IsNullOrWhiteSpace($RecruiterUsername)) {
        $recruiter = SignIn $RecruiterUsername 'Recruiter'
        Assert-Status ($recruiter.role -eq 'RECRUITER') 'Optional recruiter login role'
        $recruiterHttp = [System.Net.Http.HttpClient]::new()
        try {
            $recruiterHttp.DefaultRequestHeaders.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', [string]$recruiter.accessToken)
            $req = New-PostMessage "$ApiRoot/applications" $json
            try {
                $r = $recruiterHttp.SendAsync($req).GetAwaiter().GetResult()
                try { Assert-Status ([int]$r.StatusCode -eq 403) 'Recruiter POST /applications returns 403' }
                finally { $r.Dispose() }
            }
            finally { $req.Dispose() }
        }
        finally { $recruiterHttp.Dispose() }
    }
    Write-Host '[PASS] SCRUM-179 live integration smoke completed.'
}
finally {
    $http.Dispose()
    $guest.Dispose()
    Remove-Variable login, headers -ErrorAction SilentlyContinue
}
