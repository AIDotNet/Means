param(
    [string]$Endpoint = "http://localhost:5000/s3",
    [string]$Bucket = "means-compat",
    [string]$AccessKey = "meansadmin",
    [string]$SecretKey = "meansadminsecret",
    [string]$Region = "us-east-1",
    [switch]$SkipJsSdk
)

$ErrorActionPreference = "Stop"
$env:AWS_ACCESS_KEY_ID = $AccessKey
$env:AWS_SECRET_ACCESS_KEY = $SecretKey
$env:AWS_DEFAULT_REGION = $Region

$results = [ordered]@{}

function Add-Result($Name, $Status, $Message = "") {
    $results[$Name] = [ordered]@{ status = $Status; message = $Message }
}

if (Get-Command aws -ErrorAction SilentlyContinue) {
    try {
        aws --endpoint-url $Endpoint s3api create-bucket --bucket $Bucket | Out-Null
        aws --endpoint-url $Endpoint s3api put-object --bucket $Bucket --key aws-cli.txt --body $PSCommandPath | Out-Null
        aws --endpoint-url $Endpoint s3api head-object --bucket $Bucket --key aws-cli.txt | Out-Null
        # list-objects is the v1 API and get-bucket-location is what clients call to pick a signing region.
        aws --endpoint-url $Endpoint s3api list-objects --bucket $Bucket --delimiter / | Out-Null
        aws --endpoint-url $Endpoint s3api list-objects-v2 --bucket $Bucket --start-after aws-cli.tx | Out-Null
        aws --endpoint-url $Endpoint s3api get-bucket-location --bucket $Bucket | Out-Null
        aws --endpoint-url $Endpoint s3api get-bucket-acl --bucket $Bucket | Out-Null
        aws --endpoint-url $Endpoint s3api delete-objects --bucket $Bucket --delete "Objects=[{Key=aws-cli.txt}],Quiet=false" | Out-Null
        Add-Result "aws-cli" "passed"
    } catch {
        Add-Result "aws-cli" "failed" $_.Exception.Message
    }
} else {
    Add-Result "aws-cli" "skipped" "aws command not found"
}

if (-not $SkipJsSdk) {
    $jsMatrixScript = Join-Path $PSScriptRoot "run-aws-sdk-v3-matrix.mjs"
    if (-not (Test-Path $jsMatrixScript)) {
        Add-Result "aws-sdk-js-v3" "skipped" "run-aws-sdk-v3-matrix.mjs not found"
    } elseif (Get-Command node -ErrorAction SilentlyContinue) {
        try {
            $jsOutput = & node $jsMatrixScript --endpoint $Endpoint --access-key $AccessKey --secret-key $SecretKey --region $Region --json 2>&1
            if ($LASTEXITCODE -eq 0) {
                Add-Result "aws-sdk-js-v3" "passed"
            } elseif (($jsOutput | Out-String) -match "Unable to resolve '@aws-sdk/client-s3'") {
                Add-Result "aws-sdk-js-v3" "skipped" "@aws-sdk/client-s3 not installed (run npm ci in SDKs/examples/typescript)"
            } else {
                Add-Result "aws-sdk-js-v3" "failed" ($jsOutput | Out-String).Trim()
            }
        } catch {
            Add-Result "aws-sdk-js-v3" "failed" $_.Exception.Message
        }
    } else {
        Add-Result "aws-sdk-js-v3" "skipped" "node command not found"
    }
}

$pythonCmd = Get-Command python3 -ErrorAction SilentlyContinue
if (-not $pythonCmd) {
    $pythonCmd = Get-Command python -ErrorAction SilentlyContinue
}

if ($pythonCmd) {
    $script = @"
import sys, urllib.request
try:
    import boto3
    from botocore.config import Config
except Exception as exc:
    print(f'boto3 unavailable: {exc}')
    sys.exit(2)

s3 = boto3.client(
    's3',
    endpoint_url='$Endpoint',
    aws_access_key_id='$AccessKey',
    aws_secret_access_key='$SecretKey',
    region_name='$Region',
    config=Config(s3={'addressing_style': 'path'}),
)
try:
    s3.create_bucket(Bucket='$Bucket')
except Exception:
    pass
s3.put_object(Bucket='$Bucket', Key='boto3.txt', Body=b'boto3-compat-payload', ContentType='text/plain')
head = s3.head_object(Bucket='$Bucket', Key='boto3.txt')
assert head['ContentLength'] == len(b'boto3-compat-payload')
listed = s3.list_objects_v2(Bucket='$Bucket', Prefix='boto3')
assert any(obj['Key'] == 'boto3.txt' for obj in listed.get('Contents', []))
presigned = s3.generate_presigned_url('get_object', Params={'Bucket': '$Bucket', 'Key': 'boto3.txt'}, ExpiresIn=300)
with urllib.request.urlopen(presigned) as resp:
    assert resp.status == 200
    assert resp.read() == b'boto3-compat-payload'
s3.delete_object(Bucket='$Bucket', Key='boto3.txt')
"@
    try {
        $pyOutput = $script | & $pythonCmd.Source - 2>&1
        if ($LASTEXITCODE -eq 2) {
            Add-Result "boto3" "skipped" "boto3 module not installed"
        } elseif ($LASTEXITCODE -eq 0) {
            Add-Result "boto3" "passed"
        } else {
            Add-Result "boto3" "failed" "python exited with ${LASTEXITCODE}: $(($pyOutput | Out-String).Trim())"
        }
    } catch {
        Add-Result "boto3" "failed" $_.Exception.Message
    }
} else {
    Add-Result "boto3" "skipped" "python/python3 command not found"
}

foreach ($tool in @("rclone", "mc", "s3fs")) {
    if (Get-Command $tool -ErrorAction SilentlyContinue) {
        Add-Result $tool "available" "Install-specific smoke tests are documented but not auto-configured by this script."
    } else {
        Add-Result $tool "skipped" "$tool command not found"
    }
}

try {
    if (Get-Command aws -ErrorAction SilentlyContinue) {
        aws --endpoint-url $Endpoint s3api delete-bucket --bucket $Bucket | Out-Null
    }
} catch {}

$results | ConvertTo-Json -Depth 4

$failedSuites = @($results.GetEnumerator() | Where-Object { $_.Value.status -eq "failed" })
if ($failedSuites.Count -gt 0) {
    Write-Error "S3 compatibility matrix failed for: $(($failedSuites | ForEach-Object { $_.Key }) -join ', ')"
    exit 1
}
