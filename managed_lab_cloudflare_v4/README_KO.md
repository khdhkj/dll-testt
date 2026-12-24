# Managed Lab v4 — Cloudflare Workers + Containers

이 패키지는 v3 배포 오류를 해결하고, 실제 ILSpy C# 디컴파일 API까지 Cloudflare에서 실행하도록 구성한 프로젝트입니다.

## 이번 오류가 발생한 이유
v3 프로젝트에는 `Dockerfile`과 ASP.NET Core 서버만 있었고 Wrangler 설정(`wrangler.jsonc`)이 없었습니다. Cloudflare Workers Builds에서 `npx wrangler deploy`를 실행했지만 정적 파일 디렉터리 또는 Worker 설정을 찾지 못했습니다.

v4는 아래 구성을 추가했습니다.
- `wrangler.jsonc`: 정적 자산 폴더, Worker 진입점, Container/Durable Object 바인딩
- `src/index.js`: 정적 웹페이지 제공 및 `/api/*` 요청을 .NET 컨테이너로 프록시
- `Dockerfile`: ILSpy 서버를 컨테이너 내부 8080 포트로 실행
- `wwwroot/`: 분석기 웹페이지

## GitHub 업로드
1. ZIP을 압축 해제합니다.
2. `managed_lab_cloudflare_v4` 폴더 안의 파일과 폴더를 GitHub 저장소의 최상위(root)에 업로드합니다.
   - `wrangler.jsonc`가 저장소 최상위에 있어야 합니다.
   - `Dockerfile`, `Program.cs`, `ManagedLab.Server.csproj`, `wwwroot`, `src`도 같은 최상위에 있어야 합니다.
3. Cloudflare Workers Builds의 Root directory를 `/` 또는 비워 둡니다.
4. Deploy command는 `npx wrangler deploy`로 둡니다.
5. Build command는 비워 둡니다. Wrangler가 Dockerfile을 빌드합니다.

## Cloudflare Secret 설정
Cloudflare Dashboard → Workers & Pages → `managed-lab-ilspy` → Settings → Variables and Secrets에서 다음 secret을 추가합니다.
- Name: `DECOMPILER_API_KEY`
- Value: 길고 임의의 비밀 문자열

이 값은 웹페이지의 `서버 API 키` 입력란에 동일하게 입력합니다. 소스 코드나 GitHub에 키를 넣지 마세요.

## 배포 후 확인
1. `https://<worker-domain>/` 접속
2. `https://<worker-domain>/api/health` 접속 — JSON `ok: true` 확인
3. 분석기에서 `서버 API 키`에 secret 값을 입력
4. `Managed.zip` 업로드
5. `GoPlayKart` 검색 → 메서드 목록 → `calcKartTractionForce` 선택 → C# 복원

## 중요
- 이 구성은 Cloudflare Workers Static Assets + Cloudflare Containers 조합입니다. Pages 정적 업로드만으로는 C# 디컴파일 API가 동작하지 않습니다.
- Cloudflare Containers는 계정/플랜/지역/사용량 제한의 적용을 받습니다. 배포 전에 Cloudflare Containers 플랜 및 가격 페이지를 확인하세요.
- 첫 배포에서는 Docker 이미지 빌드 및 컨테이너 프로비저닝에 시간이 걸릴 수 있습니다.
- 이 실행 환경에서는 Cloudflare 계정에 배포하거나 실제 컨테이너를 빌드할 수 없으므로, 패키지의 정적 구성 검사는 했지만 실제 Cloudflare 빌드/디컴파일 성공은 아직 검증하지 못했습니다.
