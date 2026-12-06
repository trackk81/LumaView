# DollView 공식 사이트 (`dollview.refboard.org`) & 광고 배너 운영 가이드

`docs/` 폴더는 GitHub Pages를 통해 **`https://dollview.refboard.org/`** 주소로 무료 호스팅되며, `refboard.org`의 Google AdSense(`ca-pub-3835772846253175`) 스크립트와 `ads.txt`가 미리 연동되어 있습니다.

---

## 1. 최초 1회 설정 (서브도메인 연결 + GitHub Pages 활성화)

### ① 도메인 DNS 설정 (`refboard.org` 도메인 관리 페이지 / Cloudflare·가비아·Namecheap 등)
아래 **CNAME 레코드 1줄**을 추가하세요.

| 타입 (Type) | 이름 / 호스트 (Name / Host) | 값 / 대상 (Target / Value) | 프록시(Cloudflare 사용 시) |
| --- | --- | --- | --- |
| `CNAME` | `dollview` | `trackk81.github.io` | DNS only (회색 구름 권장) |

### ② GitHub Pages 켜기
1. GitHub 저장소(`trackk81/LumaView`) → **Settings** → 좌측 **Pages**로 이동합니다.
2. **Source**를 **Deploy from a branch**, Branch를 **`main`**, 폴더를 **`/docs`**로 선택 후 **Save**를 누릅니다.
3. `docs/CNAME` 파일 덕분에 Custom domain에 **`dollview.refboard.org`**가 자동 인식됩니다.
4. DNS 전파(보통 1~15분)가 끝나면 아래 **Enforce HTTPS** 체크박스를 켜세요.
5. `https://dollview.refboard.org/` 및 `https://dollview.refboard.org/guide.html` 접속 확인!

### ③ Google AdSense 확인
- `index.html`, `guide.html`, `faq.html`의 `<head>`에 이미 `ca-pub-3835772846253175` 스크립트가 삽입되어 있으며, `docs/ads.txt`도 동일하게 설정되어 있습니다.
- Google AdSense 콘솔 → **광고 → 사이트 기준**에서 `refboard.org`의 **자동 광고**가 켜져 있으면 서브도메인 `dollview.refboard.org`에도 광고가 자동 게재됩니다.
- 수동 디스플레이 광고 단위를 추가로 배치하고 싶다면, AdSense에서 광고 단위를 생성해 `index.html` / `guide.html` / `faq.html`의 `id="ad-top"`, `id="ad-bottom"` 영역에 붙여넣고 커밋하세요.

---

## 2. 앱 내 원격 배너 교체 방법 (`docs/banners.json`)

앱을 다시 배포하지 않아도 GitHub에서 [`docs/banners.json`](banners.json)만 수정·커밋하면 탐색기 좌측 하단 배너가 최대 6시간 내에 자동 반영됩니다.

- 최상위 `enabled`: `false`로 바꾸면 모든 사용자의 앱 배너가 즉시 숨겨집니다.
- `homepageUrl`: 설정 → 일반 → **공식 홈페이지 열기**가 연결되는 주소 (`https://dollview.refboard.org/`).
- `banners` 항목:
  - `enabled`: 개별 배너 ON/OFF
  - `lang`: `"all"` / `"ko"` / `"en"`
  - `badgeKo` / `badgeEn`: `"가이드"`, `"추천"`, `"AD"`, `"제휴"` 등
  - `titleKo` / `bodyKo` / `ctaKo` (영문: `titleEn` / `bodyEn` / `ctaEn`)
  - `imageUrl`: 선택 사항 (`https://` 이미지, 권장 `440×220`, 512KB 이하)
  - `clickUrl`: 클릭 시 외부 기본 브라우저에서 열리는 `https://` 주소
  - `weight`: 복수 배너 노출 가중치
  - `startDate` / `endDate`: 예약 기간 (`"YYYY-MM-DD"`)
