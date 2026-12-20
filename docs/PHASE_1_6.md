# Phase 1-6 · 회사용 Windows x64 배포와 운영

## 1. 배포 구조

회사 서버에 C/M 한 개와 단일 슬롯 llama.cpp 한 개를 둔다. C/M은 `127.0.0.1:8091`, 모델은 `127.0.0.1:18081`을 기본으로 사용한다. 다른 PC의 브라우저는 인증된 사내 포털로 접속하고, 서버의 포털 백엔드 또는 A/O가 C/M을 호출한다. 이 패키지는 외부 수신 포트, 방화벽 규칙, 포털 계정을 만들지 않는다.

| 구분 | 설치 위치와 운영 방식 |
|---|---|
| C/M | `C:\Program Files\ContextManager\app`에 ZIP 내용물을 직접 푼다. .NET 10 런타임이 포함된다. |
| 서비스 설정 | `C:\ProgramData\ContextManager\service.local.json`에 유지한다. 서비스 계정에는 읽기 권한만 준다. |
| 모델 및 GPU 실행 환경 | 회사에서 승인한 GGUF, llama-server.exe와 호환 DLL을 별도 경로에 준비한다. 예시 경로는 실제 장비에 맞게 바꾼다. |
| 서비스 | 이름은 `ContextManager`, 실행 계정은 `NT AUTHORITY\LocalService`다. 부팅 후 지연 자동 시작한다. |
| API 키 | 클라이언트용 키는 초기화 시 생성한다. 관리 모드의 모델 키는 C/M을 시작할 때 새로 생성하며 설정 파일에 기록하지 않는다. |

소스, SDK, 인터넷과 Ollama는 배포 PC에 필요하지 않다. ZIP에 모델, llama.cpp, CUDA DLL, A/O 및 개인 설정은 포함되지 않는다. 사용자 계정의 PATH, 매핑 드라이브나 로그인한 사용자의 Ollama 설치에 의존하지 않도록 모델 실행 환경을 구성한다. 프로그램과 모델 파일은 일반 사용자가 바꿀 수 없는 로컬 폴더에 둔다. 실행 파일과 DLL은 서비스에서 읽고 실행할 수 있어야 하며 GGUF는 읽을 수 있어야 한다.

## 2. 설치 전 확인

배포받은 ZIP의 SHA-256을 별도로 전달받은 값과 비교한다. 내부 목록은 압축 해제 중 누락·변경 확인용이다. 설치 경로에는 다른 버전의 파일을 섞지 않는다. 아래 예시는 관리자 PowerShell에서 실행한다. 관리 도구는 Windows PowerShell 5.1 이상에서, 실모델 시험 스크립트는 PowerShell 7.2 이상에서 실행한다. 회사 스크립트 서명 정책을 적용한다.

```powershell
Get-FileHash .\ContextManager-0.1.0-phase.1.6-win-x64.zip -Algorithm SHA256
$root = Join-Path $env:ProgramFiles 'ContextManager\app'
Expand-Archive .\ContextManager-0.1.0-phase.1.6-win-x64.zip -DestinationPath $root
Set-Location $root
.\scripts\Manage-Service.ps1 Inspect
```

관리 모드에서는 기존 모델 서버를 자동으로 인수하지 않는다. 기존 서버가 같은 포트를 사용하면 아래의 외부 모드 또는 별도 포트를 선택한다. C/M과 모델의 기존 실행 여부도 확인한다.

```powershell
Get-NetTCPConnection -State Listen -LocalPort 8091,18081 -ErrorAction SilentlyContinue
Get-Service -Name ContextManager -ErrorAction SilentlyContinue
```

## 3. 초기화 및 등록

다음 경로는 예시다. 8,192토큰은 개인 PC 검증값이다. 회사 모델의 컨텍스트와 GPU 레이어 수는 장비 검증 후 조정한다. CUDA DLL이 실행 파일과 같은 폴더에 있으면 별도 `-RuntimeDirectory`를 생략할 수 있다.

```powershell
$params = @{
    LlamaExe = 'D:\AI\llama\llama-server.exe'
    ModelFile = 'D:\AI\models\model.gguf'
    RuntimeDirectory = 'D:\AI\llama\cuda'
    ContextSize = 8192
    GpuLayers = 99
    Port = 8091
    LlamaPort = 18081
}
.\scripts\Manage-Service.ps1 Initialize @params
.\scripts\Manage-Service.ps1 Validate
.\scripts\Manage-Service.ps1 Install -WaitSeconds 180
.\scripts\Manage-Service.ps1 Status
```

- `Initialize`는 설정 폴더가 이미 있으면 중지한다. 기존 설정을 덮어쓰지 않는다. 설정 변경은 보호된 파일에서 수행하고, 수정 후 `Validate`와 `Restart`로 적용한다. `service.example.json`은 예시이며 빈 키로 실행할 수 없다.
- `Install`은 서비스 전용 SID에 설정 읽기를 허용하고 이벤트 원본, 복구 정책 및 지연 자동 시작을 등록한다. 이미 등록된 같은 이름의 타 서비스를 변경하지 않는다. 등록 후 모델 준비 시간이 초과된 경우 서비스를 그대로 두므로 로그와 `Status`를 먼저 확인한다.
- 관리 모드는 `ManagedLlama`에 지정된 실행 파일에 `-np 1 --metrics --no-slots --no-ui --offline`을 적용한다. `DisableReasoning` 기본값은 true다. 모델 서버가 `--reasoning off`를 지원하지 않으면 false로 바꾼다.
- 외부 모드는 초기화한 설정에서 `ManagedLlama` 항목 전체를 제거하고 대신 별도 모델 서버의 `ExternalLlamaKey`를 넣는다. `Model`은 외부 서버의 모델 ID와 일치해야 한다. 두 키는 서로 다른 32~256자의 공백 없는 ASCII 문자열을 사용한다. 외부 서버의 시작·종료·재시작은 기존 운영 도구가 담당한다.
- `Alias`는 호출자가 쓰는 이름이며 기본값은 `local-chat`이다. `TimeoutSeconds`는 생성 제한 시간, `SafetyMarginTokens`는 안전 여유다. 파일 모드는 환경 변수 설정과 혼합하지 않는다. 인수 없는 실행은 개인용 환경 변수 방식을 유지한다.

## 4. 인수 시험

설치 PC에서 아래 항목을 확인한다. 테스트 질문에는 실제 업무 자료를 사용하지 않는다.

1. `Get-Service ContextManager`의 상태가 Running이고 `Manage-Service.ps1 Status`가 available인지 확인한다.
2. 클라이언트에는 `ClientKey` 값만 회사의 비밀 관리 방식으로 전달한다. 전체 설정 파일을 클라이언트에 복사하지 않는다. A/O에는 해당 프로세스의 `CONTEXT_MANAGER_API_KEY`를 설정하고 `--cm-interactive`를 사용한다.
3. PowerShell 7에서 아래 예시로 합성 질문을 시험한다. 현재 Qwen3 시험은 한국어 지시와 인용을 포함한다. 모델을 교체할 때 [토큰 미리보기](PHASE_1_5.md)와 실제 사용량도 비교한다.

```powershell
$config = Get-Content "$env:ProgramData\ContextManager\service.local.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$previous = $env:CONTEXT_MANAGER_API_KEY
try {
    $env:CONTEXT_MANAGER_API_KEY = $config.ClientKey
    .\scripts\Test-Llama.ps1 -Port $config.Port -Model $config.Alias
    .\scripts\Test-Context.ps1 -Port $config.Port -Model $config.Alias
    .\scripts\Test-Inference.ps1 -Port $config.Port -Model $config.Alias
} finally {
    $env:CONTEXT_MANAGER_API_KEY = $previous
    Remove-Variable config
}
```

4. 사용 중인 작업이 없는 시간에 `Stop`, `Start`, `Restart`를 확인한다. 재부팅 시험은 회사 점검 시간에 수행하고 로그인 전 서비스 실행과 모델 로드를 확인한다.
5. 실제 장비에서 서비스 계정의 GPU 사용과 모델 파일 읽기 권한을 확인한다. 이 절차는 콘솔 시험만으로 확인할 수 없다.

## 5. 장애 대응과 원복

| 증상 | 동작 및 확인 항목 |
|---|---|
| 모델이 종료됨 | C/M은 503으로 생성을 차단한다. 관리 모드는 2초부터 최대 60초 간격까지 재시작을 시도한다. 모델이 1분 이상 유지되면 간격을 초기화한다. |
| 모델 포트 충돌 | 다른 프로세스를 종료하지 않는다. 사용할 수 있는 포트로 변경하거나 외부 모드를 사용한다. |
| C/M 프로세스 비정상 종료 | Windows Job Object가 관리 중인 모델을 정리한다. 서비스 등록 시 SCM 복구 지연은 5초, 15초, 이후 60초다. 정상적인 서비스 중지는 자동 재시작 대상이 아니다. |
| 서비스가 실행되지만 모델 미준비 | Windows 응용 프로그램 로그의 ContextManager 원본, 실행 파일과 DLL 접근, GGUF 경로, GPU 메모리, 포트, 모델 ID와 키를 확인한다. 관리 모드는 모델 표준 출력과 오류 원문을 저장하지 않는다. |
| 추론 중 차단 | [상태와 취소 절차](PHASE_1_4.md)를 확인한다. 이미 실행된 질문을 자동 재전송하지 않는다. |

```powershell
.\scripts\Manage-Service.ps1 Status
.\scripts\Manage-Service.ps1 Stop
.\scripts\Manage-Service.ps1 Start
.\scripts\Manage-Service.ps1 Restart
Get-WinEvent -FilterHashtable @{LogName='Application'; ProviderName='ContextManager'} -MaxEvents 10
```

버전 변경 시 서비스를 중지하고 이전 app 폴더를 보관한다. 새 ZIP은 비어 있는 기존 설치 경로에 풀고 `Inspect`, `Validate`, `Start`를 실행한다. 실패하면 서비스를 중지하고 이전 폴더와 호환 설정을 복원한다. 설정 파일은 app 폴더에 두지 않는다.

서비스를 제거하려면 `Manage-Service.ps1 Uninstall`을 사용한다. 이 명령은 서비스 등록을 해제하고 서비스의 설정 접근을 제거한다. 실행 파일, 모델, 설정, 이벤트 원본과 기록은 보존한다. 다시 설치할 때는 기존 설정을 확인한 후 `Install`을 실행한다.

## 6. 개발 PC의 별도 검증

저장소 루트에서 .NET 10 SDK로 테스트하고 새 출력 폴더에 패키지를 만든다. 오프라인 빌드 캐시는 `-RestoreSource`로 지정할 수 있다.

```powershell
dotnet test ContextManager.slnx -c Release
.\scripts\Publish-Windows.ps1 -OutputDirectory .\artifacts\release
```

별도 포트와 임시 설정으로 관리 모드 복구를 검사한다. 이 시험은 Windows 서비스 등록을 변경하지 않는다. 기본 시험 포트는 18092와 18082다. 시험용 모델을 하나 더 올리므로 여유 GPU 메모리가 필요하다.

```powershell
.\scripts\Test-Deployment.ps1 -AppPath "$root\ContextManager.Api.exe" -LlamaExe $params.LlamaExe -ModelFile $params.ModelFile -RuntimeDirectory $params.RuntimeDirectory
```

실제 배포 실행 파일에서 인증 거절, 정상 생성, 모델 강제 종료와 재기동, C/M 비정상 종료 시 자식 정리, 재실행 후 한국어 답변을 검사한다. 이 시험은 관리자 권한이 필요한 서비스 등록·부팅 검증과 따로 기록한다.
