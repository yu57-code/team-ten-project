# =====================================================
# 病歷圖片去識別化流程（全部於本機執行）
#
#   1. (選用) PaddleOCR 第一階段辨識          .venv
#   2. Presidio 個資偵測 + OCR 座標對應       .venv-deid
#   3. 圖片實際遮蔽 + 重新 OCR                .venv
#   4. 驗證並產生去識別化 JSON                .venv-deid
#
# 兩個虛擬環境以 JSON 交換資料（避免 PyYAML 相依性衝突）
#
# PDF：加上 -Pdf，逐頁轉圖片後執行上述流程，最後合併並跨頁檢查
#   .\ocr\run_image_deid.ps1 -Pdf test_pdfs\sample.pdf
# =====================================================

param(
    [string]$Image = "test_images\patient_test.jpg",
    [string]$OcrJson = "output\private\patient_test_ocr_result.json",
    [string]$Name = "patient_test",
    [switch]$RunInitialOcr,
    [string]$ExpectedPii = "",
    [string]$Pdf = "",
    [string]$PdfOcrJsonPath = "",
    [string]$PdfPageImageDir = "",
    [string]$ResultDirectory = "",
    [string]$OcrPython = "",
    [string]$DeidPython = ""
)

$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $PSScriptRoot
$OcrDir = Join-Path $Root "ocr"
$Py = Join-Path $Root ".venv\Scripts\python.exe"
$PyDeid = Join-Path $Root ".venv-deid\Scripts\python.exe"

function Resolve-ProjectPath([string]$Path) {
    if ([System.IO.Path]::IsPathRooted($Path)) { return $Path }
    return Join-Path $Root $Path
}

$Image = Resolve-ProjectPath $Image
$OcrJson = Resolve-ProjectPath $OcrJson
if ($OcrPython) { $Py = Resolve-ProjectPath $OcrPython }
if ($DeidPython) { $PyDeid = Resolve-ProjectPath $DeidPython }
if ($ExpectedPii) { $ExpectedPii = Resolve-ProjectPath $ExpectedPii }
$ExpectedPiiArgs = @()
if ($ExpectedPii) { $ExpectedPiiArgs = @("--expected-pii", $ExpectedPii) }

if ($Pdf) {
    $Pdf = Resolve-ProjectPath $Pdf
    if (-not $PSBoundParameters.ContainsKey("Name")) {
        $Name = [System.IO.Path]::GetFileNameWithoutExtension($Pdf)
    }
}

$OutputDir = Join-Path $Root "output"
if ($ResultDirectory) { $OutputDir = Resolve-ProjectPath $ResultDirectory }
$PrivateDir = Join-Path $OutputDir "private"

$Plan = Join-Path $PrivateDir "${Name}_mask_plan.json"
$Report = Join-Path $PrivateDir "${Name}_redaction_report.json"
$ReOcr = Join-Path $PrivateDir "${Name}_reocr_raw.json"
$Verification = Join-Path $PrivateDir "${Name}_verification_report.json"
$DeidImage = Join-Path $OutputDir "${Name}_deidentified.png"
$FinalJson = Join-Path $OutputDir "${Name}_deidentified.json"
# 驗證通過後，上述暫存檔整併為這一份本機紀錄（含原始個資，不可上傳）
$PrivateRecord = Join-Path $PrivateDir "${Name}_private_record.json"

# 中文輸出與離線執行（不檢查線上模型來源）
$env:PYTHONIOENCODING = "utf-8"
$env:PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK = "True"

$Execution = [ordered]@{
    schema_version = "deid_execution_diagnostics/v1"
    stages = [System.Collections.Generic.List[object]]::new()
    diagnostic_issues = [System.Collections.Generic.List[object]]::new()
}
$ExecutionPath = Join-Path $PrivateDir "execution_diagnostics.json"
if (Test-Path -LiteralPath $ExecutionPath) {
    $ExecutionPath = Join-Path $PrivateDir ("execution_diagnostics_{0}.json" -f [guid]::NewGuid().ToString("N"))
}
$ExecutionSaved = $false
$ExecutionWriteWarning = $false

function Add-Stage([string]$Name, $Page = $null) {
    $entry = [ordered]@{
        stage = $Name; status = "NOT_RUN"; failure_reason_code = $null
        page_number = $Page; exit_code = $null; started_at = $null; finished_at = $null
    }
    $Execution.stages.Add($entry)
    return $entry
}

function Set-Stage($Entry, [string]$Status, $Reason, $Process = $null, [switch]$WholeProcess) {
    $Entry.status = $Status
    $Entry.failure_reason_code = $Reason
    if ($null -ne $Process) {
        $Entry.exit_code = $Process.code
        if ($WholeProcess) {
            $Entry.started_at = $Process.started
            $Entry.finished_at = $Process.finished
        }
    }
}

function Add-DiagnosticIssue($Entry, [string]$Reason) {
    $Execution.diagnostic_issues.Add([ordered]@{
        stage = $Entry.stage; page_number = $Entry.page_number; failure_reason_code = $Reason
    })
}

function Save-ExecutionDiagnostics {
    $temp = Join-Path $PrivateDir (".execution_{0}.tmp" -f [guid]::NewGuid().ToString("N"))
    try {
        $json = ConvertTo-Json -InputObject $Execution -Depth 8
        [IO.File]::WriteAllText($temp, $json, [Text.UTF8Encoding]::new($false))
        if ($script:ExecutionSaved) {
            [IO.File]::Replace($temp, $ExecutionPath, [System.Management.Automation.Language.NullString]::Value)
        } else {
            [IO.File]::Move($temp, $ExecutionPath)
            $script:ExecutionSaved = $true
        }
    } catch {
        if (-not $script:ExecutionWriteWarning) {
            $script:ExecutionWriteWarning = $true
            Write-Host "EXECUTION_DIAGNOSTIC_WRITE_FAILED"
        }
    } finally {
        if ([IO.File]::Exists($temp)) {
            try { [IO.File]::Delete($temp) } catch { }
        }
    }
}

function Test-StepOutput([string]$Path, $Process) {
    return [IO.File]::Exists($Path) -and
        [IO.File]::GetLastWriteTimeUtc($Path) -ge [DateTimeOffset]::Parse($Process.started).UtcDateTime
}

function Read-PrivateReport([string]$Path, $Entry, $Process, [switch]$Required) {
    if (-not (Test-StepOutput $Path $Process)) {
        if ($Required) { Add-DiagnosticIssue $Entry "DIAGNOSTIC_REPORT_MISSING" }
        return $null
    }
    try {
        $report = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($null -eq $report -or $report -isnot [pscustomobject]) { throw "INVALID_REPORT" }
        return $report
    } catch {
        Add-DiagnosticIssue $Entry "DIAGNOSTIC_REPORT_UNREADABLE"
        return $null
    }
}

function Invoke-Step([string]$Python, [string[]]$Arguments) {
    $process = @{ code = $null; started = [DateTime]::UtcNow.ToString("o"); finished = $null
        diagnostic_write_failed = $false; reocr_started = $false; invalid_expected_pii = $false }
    Push-Location $OcrDir
    try {
        # Only exact protocol markers survive. Never save or display child output.
        $PSNativeCommandUseErrorActionPreference = $false
        $previousOutputEncoding = [Console]::OutputEncoding
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $application = Get-Command -Name $Python -CommandType Application -ErrorAction Stop | Select-Object -First 1
        # Windows PowerShell represents native stderr as non-terminating errors.
        $ErrorActionPreference = "Continue"
        $global:LASTEXITCODE = $null
        & $application.Source @Arguments 2>&1 | ForEach-Object {
            if ($_ -isnot [string]) { return }
            if ($_ -cin @("IMAGE_DIAGNOSTIC_WRITE_FAILED", "PAGE_DIAGNOSTIC_WRITE_FAILED",
                         "MERGE_DIAGNOSTIC_WRITE_FAILED")) { $process.diagnostic_write_failed = $true }
            if ($_ -ceq "開始對去識別化圖片重新 OCR...") { $process.reocr_started = $true }
            if ($_ -ceq "INVALID_EXPECTED_PII_CONTRACT") { $process.invalid_expected_pii = $true }
        }
        $process.code = $global:LASTEXITCODE
    } catch {
        # A startup error propagates as exit 1 just like a PowerShell error.
    } finally {
        if ($previousOutputEncoding) { [Console]::OutputEncoding = $previousOutputEncoding }
        $process.finished = [DateTime]::UtcNow.ToString("o")
        Pop-Location
    }
    return $process
}

function Complete-Step($Entry, $Process, $FailureReason = "PROCESS_EXECUTION_FAILED") {
    if ($Process.diagnostic_write_failed) { Add-DiagnosticIssue $Entry "PYTHON_DIAGNOSTIC_WRITE_FAILED" }
    if ($null -ne $Process.code -and $Process.code -eq 0) {
        Set-Stage $Entry "PASS" $null $Process -WholeProcess
    } else {
        Set-Stage $Entry "FAIL" $FailureReason $Process -WholeProcess
    }
}

function Stop-OnProcessFailure($Entry, $Process) {
    Save-ExecutionDiagnostics
    if ($null -eq $Process.code -or $Process.code -ne 0) {
        Write-Host ("{0}: {1}" -f $Entry.stage, $Entry.failure_reason_code)
        if ($null -eq $Process.code) { exit 1 }
        exit $Process.code
    }
}

function Check-Artifacts($Entry, [string[]]$Paths) {
    $Entry.started_at = [DateTime]::UtcNow.ToString("o")
    if (@($Paths | Where-Object { -not [IO.File]::Exists($_) }).Count) {
        Set-Stage $Entry "FAIL" "REQUIRED_ARTIFACT_MISSING"
        Write-Host "REQUIRED_ARTIFACT_MISSING"
    } else {
        Set-Stage $Entry "PASS" $null
    }
    $Entry.finished_at = [DateTime]::UtcNow.ToString("o")
}

function Invoke-MaskPlan($Entry, [string[]]$Arguments, [string[]]$Paths) {
    $process = Invoke-Step $PyDeid $Arguments
    $halted = $false
    $missing = $false
    $unknown = $false
    foreach ($path in $Paths) {
        $report = Read-PrivateReport $path $Entry $process -Required:($process.code -eq 0)
        if ($report.status -ceq "HALTED") { $halted = $true }
        if (-not (Test-StepOutput $path $process)) { $missing = $true }
        if ($report.status -cne "READY") { $unknown = $true }
    }
    $reason = if ($halted) { "MASK_PLAN_HALTED" }
    elseif ($process.invalid_expected_pii) { "INVALID_EXPECTED_PII_CONTRACT" }
    else { "PROCESS_EXECUTION_FAILED" }
    Complete-Step $Entry $process $reason
    if ($process.code -eq 0 -and $unknown) {
        $reason = if ($missing) { "REQUIRED_ARTIFACT_MISSING" } elseif ($halted) { "MASK_PLAN_HALTED" } else { "DIAGNOSTIC_RESULT_UNKNOWN" }
        Set-Stage $Entry "FAIL" $reason $process -WholeProcess
    }
    Stop-OnProcessFailure $Entry $process
}

function Invoke-PageRedaction($ImageStage, $ReocrStage, [string[]]$Arguments, $OutputImage, $ReocrPath, $ReportPath) {
    $process = Invoke-Step $Py $Arguments
    $report = Read-PrivateReport $ReportPath $ImageStage $process -Required:($process.code -eq 0)
    $pixelFailed = @($report.checks | Where-Object { $_.passed -eq $false }).Count -gt 0
    if ($process.diagnostic_write_failed) { Add-DiagnosticIssue $ImageStage "PYTHON_DIAGNOSTIC_WRITE_FAILED" }
    if ($pixelFailed) {
        Set-Stage $ImageStage "FAIL" "PIXEL_VERIFICATION_FAILED" $process
    } elseif ((Test-StepOutput $OutputImage $process) -and ($process.code -eq 0 -or $process.reocr_started -or $report)) {
        Set-Stage $ImageStage "PASS" $null $process
    } elseif ($process.code -eq 0) {
        Set-Stage $ImageStage "FAIL" "REQUIRED_ARTIFACT_MISSING" $process
    } else {
        Set-Stage $ImageStage "FAIL" "PROCESS_EXECUTION_FAILED" $process
    }
    if (Test-StepOutput $ReocrPath $process) {
        Set-Stage $ReocrStage "PASS" $null $process
    } elseif ($process.code -eq 0) {
        Set-Stage $ReocrStage "FAIL" "REQUIRED_ARTIFACT_MISSING" $process
    } elseif ($process.reocr_started) {
        Set-Stage $ReocrStage "FAIL" "PROCESS_EXECUTION_FAILED" $process
    }
    $failed = if ($ImageStage.status -eq "FAIL") { $ImageStage } elseif ($ReocrStage.status -eq "FAIL") { $ReocrStage } else { $ImageStage }
    if ($failed.status -ne "FAIL" -and $process.code -ne 0) {
        $reason = if ($process.diagnostic_write_failed) { "PYTHON_DIAGNOSTIC_WRITE_FAILED" } else { "PROCESS_EXECUTION_FAILED" }
        if (-not $process.diagnostic_write_failed) { Add-DiagnosticIssue $failed $reason }
        Save-ExecutionDiagnostics
        Write-Host $reason
        exit $process.code
    }
    Stop-OnProcessFailure $failed $process
}

function Invoke-PageVerification($Entry, [string[]]$Arguments, $ReportPath, $PageOutput, $RecordPath = $null) {
    $process = Invoke-Step $PyDeid $Arguments
    $report = if ($process.code -eq 0 -and $RecordPath) {
        $record = Read-PrivateReport $RecordPath $Entry $process -Required
        if ($record) { $record.pages[0].verification_report }
    } else {
        Read-PrivateReport $ReportPath $Entry $process -Required:($process.code -eq 0)
    }
    $reason = if ($process.invalid_expected_pii) { "INVALID_EXPECTED_PII_CONTRACT" }
    elseif ($process.code -eq 2 -and
        ($report.passed_automated_checks -eq $false -or $process.diagnostic_write_failed)) {
        "PII_VERIFICATION_FAILED"
    } elseif ($process.diagnostic_write_failed) {
        "PYTHON_DIAGNOSTIC_WRITE_FAILED"
    } else { "PROCESS_EXECUTION_FAILED" }
    Complete-Step $Entry $process $reason
    if ($process.code -eq 0 -and -not (Test-StepOutput $PageOutput $process)) {
        Set-Stage $Entry "FAIL" "REQUIRED_ARTIFACT_MISSING" $process -WholeProcess
    } elseif ($process.code -eq 0 -and $report.passed_automated_checks -ne $true) {
        Set-Stage $Entry "FAIL" "DIAGNOSTIC_RESULT_UNKNOWN" $process -WholeProcess
    }
    Stop-OnProcessFailure $Entry $process
}

function Invoke-Merge($CrossStage, $MergeStage, [string[]]$Arguments) {
    $process = Invoke-Step $PyDeid $Arguments
    $checks = if ($process.code -eq 0) {
        (Read-PrivateReport $PrivateRecord $MergeStage $process -Required).cross_page_checks
    } else {
        (Read-PrivateReport $MergeVerification $CrossStage $process).checks
    }
    if ($process.diagnostic_write_failed) { Add-DiagnosticIssue $MergeStage "PYTHON_DIAGNOSTIC_WRITE_FAILED" }
    $mergeCheck = $checks | Where-Object { $_.name -ceq "no_known_pii_in_merged_json" }
    $crossChecks = @($checks | Where-Object { $_.name -cin @("all_pages_passed_automated_checks", "no_known_pii_across_pages") })
    if ($crossChecks.Count -eq 2 -and @($crossChecks | Where-Object { $_.passed -eq $true }).Count -eq 2) {
        Set-Stage $CrossStage "PASS" $null $process
        if ($mergeCheck.passed -eq $false) {
            Set-Stage $MergeStage "FAIL" "PII_VERIFICATION_FAILED" $process
        } elseif ($process.code -eq 0 -and (Test-StepOutput $FinalJson $process)) {
            Set-Stage $MergeStage "PASS" $null $process
        } elseif ($process.code -eq 0) {
            Set-Stage $MergeStage "FAIL" "REQUIRED_ARTIFACT_MISSING" $process
        } else {
            Set-Stage $MergeStage "FAIL" "PROCESS_EXECUTION_FAILED" $process
        }
        Stop-OnProcessFailure $MergeStage $process
    } else {
        $reason = if (@($crossChecks | Where-Object { $_.passed -eq $false }).Count) {
            "PII_VERIFICATION_FAILED"
        } elseif ($process.invalid_expected_pii) { "INVALID_EXPECTED_PII_CONTRACT" }
        elseif ($process.code -eq 0) { "DIAGNOSTIC_RESULT_UNKNOWN" }
        elseif ($process.code -eq 2 -and $process.diagnostic_write_failed) { "VERIFICATION_STAGE_UNKNOWN" }
        else { "PROCESS_EXECUTION_FAILED" }
        Set-Stage $CrossStage "FAIL" $reason $process
        Stop-OnProcessFailure $CrossStage $process
    }
}

$InitialStage = Add-Stage "INITIAL_OCR"
$PlanStage = Add-Stage "MASK_PLAN"
$CrossStage = Add-Stage "CROSS_PAGE_VERIFICATION"
$MergeStage = Add-Stage "MERGED_JSON"
$ArtifactStage = Add-Stage "REQUIRED_ARTIFACTS"
$MergeVerification = Join-Path $PrivateDir ("{0}_deidentified_merge_verification_report.json" -f $Name)
try {
New-Item -ItemType Directory -Force -Path $PrivateDir | Out-Null
Save-ExecutionDiagnostics
if ($Pdf) {
    # ---------- PDF：逐頁處理 ----------
    # 原始頁面圖片與 OCR 含個資，存放於 private
    $PdfOcrJson = Join-Path $PrivateDir "${Name}_ocr_result.json"
    $PageImageDir = Join-Path $PrivateDir "${Name}_pages"
    if ($PdfOcrJsonPath -or $PdfPageImageDir) {
        if (-not $PdfOcrJsonPath -or -not $PdfPageImageDir -or $RunInitialOcr) {
            throw "重用原始 OCR 時必須提供 JSON 與頁面目錄。"
        }
        $PdfOcrJson = Resolve-ProjectPath $PdfOcrJsonPath
        $PageImageDir = Resolve-ProjectPath $PdfPageImageDir
        if (-not (Test-Path -LiteralPath $PdfOcrJson -PathType Leaf) -or
            -not (Test-Path -LiteralPath $PageImageDir -PathType Container)) {
            throw "找不到既有的 OCR JSON 或頁面目錄。"
        }
    }
    $DeidPageDir = Join-Path $OutputDir "${Name}_deidentified_pages"
    New-Item -ItemType Directory -Force $DeidPageDir | Out-Null

    # 開始前移除舊的合併結果，避免流程中途停止時誤用過期檔案
    if (Test-Path $FinalJson) { Remove-Item $FinalJson }

    if ($RunInitialOcr -or -not (Test-Path $PdfOcrJson)) {
        $process = Invoke-Step $Py @(
            "test_pdf.py", "--pdf", $Pdf, "--output", $PdfOcrJson, "--image-dir", $PageImageDir
        )
        Complete-Step $InitialStage $process
        Stop-OnProcessFailure $InitialStage $process
    }

    $PageCount = (Get-Content $PdfOcrJson -Raw -Encoding UTF8 | ConvertFrom-Json).total_pages

    # 一次偵測所有頁面：某頁確認的個資（例如醫師姓名）在其他頁無標籤出現時也會遮蔽
    $pageStages = @{}
    $pagePlanPaths = @()
    $requiredArtifacts = @($FinalJson)
    for ($page = 1; $page -le $PageCount; $page++) {
        $pageStages[$page] = @{
            image = Add-Stage "IMAGE_REDACTION" $page
            reocr = Add-Stage "REOCR" $page
            verify = Add-Stage "PAGE_VERIFICATION" $page
        }
        $pagePlanPaths += Join-Path $PrivateDir ("{0}_p{1:D3}_mask_plan.json" -f $Name, $page)
        $requiredArtifacts += Join-Path $DeidPageDir ("page_{0:D3}.png" -f $page)
    }
    Save-ExecutionDiagnostics
    Invoke-MaskPlan $PlanStage (@(
        "pii_block_detector.py", "--ocr-json", $PdfOcrJson, "--all-pages",
        "--plan", (Join-Path $PrivateDir "${Name}_p{page}_mask_plan.json")
    ) + $ExpectedPiiArgs) $pagePlanPaths
    $PageFinals = @()
    $PagePlans = @()
    $PageReports = @()
    $PageVerifications = @()
    $PageReOcrs = @()

    for ($page = 1; $page -le $PageCount; $page++) {
        $p = "p{0:D3}" -f $page
        $PagePlan = Join-Path $PrivateDir "${Name}_${p}_mask_plan.json"
        $PageReport = Join-Path $PrivateDir "${Name}_${p}_redaction_report.json"
        $PageReOcr = Join-Path $PrivateDir "${Name}_${p}_reocr_raw.json"
        $PageVerification = Join-Path $PrivateDir "${Name}_${p}_verification_report.json"
        $PageFinal = Join-Path $PrivateDir "${Name}_${p}_deidentified.json"
        $PageImage = Join-Path $PageImageDir ("page_{0:D3}.png" -f $page)
        $PageDeidImage = Join-Path $DeidPageDir ("page_{0:D3}.png" -f $page)

        $stages = $pageStages[$page]
        Invoke-PageRedaction $stages.image $stages.reocr @(
            "image_redactor.py", "--image", $PageImage, "--plan", $PagePlan,
            "--output", $PageDeidImage, "--reocr-json", $PageReOcr, "--report", $PageReport
        ) $PageDeidImage $PageReOcr $PageReport

        $pageVerifyArgs = @(
            "verify_deid.py", "--plan", $PagePlan, "--report", $PageReport,
            "--reocr-json", $PageReOcr, "--output", $PageFinal,
            "--verification-report", $PageVerification,
            "--source-type", "pdf", "--page", $page
        )
        $pageVerifyArgs += $ExpectedPiiArgs
        Invoke-PageVerification $stages.verify $pageVerifyArgs $PageVerification $PageFinal

        $PageFinals += $PageFinal
        $PagePlans += $PagePlan
        $PageReports += $PageReport
        $PageVerifications += $PageVerification
        $PageReOcrs += $PageReOcr
    }

    Invoke-Merge $CrossStage $MergeStage (
        @("verify_deid.py", "--output", $FinalJson, "--source-file", (Split-Path -Leaf $Pdf),
          "--private-record", $PrivateRecord,
          "--merge-pages") + $PageFinals + @("--merge-plans") + $PagePlans +
        @("--merge-reports") + $PageReports + @("--merge-verifications") + $PageVerifications +
        @("--merge-reocr") + $PageReOcrs + $ExpectedPiiArgs
    )

    Check-Artifacts $ArtifactStage $requiredArtifacts
    exit 0
}

$ImageStage = Add-Stage "IMAGE_REDACTION" 1
$ReocrStage = Add-Stage "REOCR" 1
$VerifyStage = Add-Stage "PAGE_VERIFICATION" 1
Save-ExecutionDiagnostics
if ($RunInitialOcr) {
    $process = Invoke-Step $Py @("ocr_engine.py", "--image", $Image, "--output", $OcrJson)
    Complete-Step $InitialStage $process
    Stop-OnProcessFailure $InitialStage $process
}

Invoke-MaskPlan $PlanStage (@(
    "pii_block_detector.py", "--ocr-json", $OcrJson, "--plan", $Plan
) + $ExpectedPiiArgs) @($Plan)

Invoke-PageRedaction $ImageStage $ReocrStage @(
    "image_redactor.py", "--image", $Image, "--plan", $Plan,
    "--output", $DeidImage, "--reocr-json", $ReOcr, "--report", $Report
) $DeidImage $ReOcr $Report

$verifyArgs = @(
    "verify_deid.py", "--plan", $Plan, "--report", $Report,
    "--reocr-json", $ReOcr, "--output", $FinalJson,
    "--verification-report", $Verification, "--private-record", $PrivateRecord
)

$verifyArgs += $ExpectedPiiArgs

Invoke-PageVerification $VerifyStage $verifyArgs $Verification $FinalJson $PrivateRecord
Check-Artifacts $ArtifactStage @($FinalJson, $DeidImage)
} catch {
    Add-DiagnosticIssue $ArtifactStage "POWERSHELL_EXECUTION_FAILED"
    Write-Host "POWERSHELL_EXECUTION_FAILED"
    exit 1
} finally {
    Save-ExecutionDiagnostics
}
