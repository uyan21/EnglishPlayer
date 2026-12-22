# 영어 듣기 플레이어 (EnglishPlayer)

영어 영상과 유튜브를 **영어 자막과 한글 자막을 함께 띄워 놓고 문장 단위로** 듣는 Windows 프로그램이에요.
유튜브 링크를 붙여 넣으면 영상의 영어 자막을 가져와 Claude로 문장을 다듬고 한국어로 번역해 줘요.

## 할 수 있는 것

- **문장 단위 듣기**: 이전/다음 문장, 지금 문장 다시 듣기, 한 문장 반복, 문장마다 멈춤, 0.75배속
- **자막 켜고 끄기**: 영어만, 한글만, 둘 다. 한글을 끄고 들은 뒤 켜서 확인하는 식으로 공부할 수 있어요
- **유튜브 링크**: 영상은 내려받지 않고 프로그램 안에서 재생해요
  - 앞 2분을 먼저 번역해서 바로 재생하고, 나머지는 보는 동안 5분 단위로 이어서 번역해요
  - 한 번 번역한 영상은 저장돼서 다시 열면 바로 나와요 (중간에 닫아도 이어서 번역)
  - 번역 모델 선택: Haiku 5.5 / Sonnet 5.6 / Opus 5.6(기본) / Fable 5.2, [다시 번역]으로 모델별 결과 비교
- **유튜브 로그인**: [유튜브 로그인]으로 YouTube Premium 계정에 로그인하면 광고 없이 재생돼요. 로그인 정보는 이 프로그램 전용 브라우저 프로필(data\WebView2)에만 남고, [설정]에서 로그아웃할 수 있어요.
  구글이 앱 안 로그인을 막는 경우엔 영상을 기본 브라우저에서 열 수 있게 안내해요.
- **내 PC 영상**: 같은 이름의 `.en.srt` / `.ko.srt` 자막을 자동으로 읽어요
- **시청 기록**: 어디까지 봤는지 기억하고, 다시 열면 이어서 재생해요 (H)

## 단축키

| 키 | 기능 | 키 | 기능 |
|---|---|---|---|
| ← / → | 이전 / 다음 문장 | R | 지금 문장 다시 듣기 |
| Space | 재생 / 정지 | L | 한 문장 반복 |
| P | 문장마다 멈춤 | S | 느리게 (0.75배) |
| E / K | 영어 / 한글 자막 | H | 시청 기록 |
| Home | 처음부터 | O | 파일 열기 |

## 필요한 것

- Windows 10/11 (x64)
- 번역: [Claude Code](https://claude.com/claude-code) 설치 + 로그인 (Pro/Max 구독). 로그인이 안 되어 있으면 프로그램이 로그인 창을 열어 줘요.
  또는 [설정]에서 Claude API 키 방식으로 바꿀 수 있어요.
- 유튜브 재생: Microsoft Edge WebView2 런타임 (Windows 10/11 대부분엔 이미 있어요)
- 영어 자막이 없는 유튜브 영상: 파이썬 + `faster-whisper` 가 있을 때만 음성 받아쓰기로 처리해요 (선택)

## 설치

**설치 파일 (권장)** — [Releases](https://github.com/uyan21/EnglishPlayer/releases/latest)에서 `EnglishPlayer-Setup.exe`를 받아 실행하세요.

- 관리자 권한 없이 사용자 폴더에 설치되고, 바탕화면·시작 메뉴에 "영어 듣기 플레이어" 바로가기가 생겨요.
- 새 버전이 나오면 프로그램 위쪽에 알림이 뜨고, [업데이트]를 누르면 받아서 다시 시작해요.
- 서명되지 않은 개인 프로그램이라 처음 실행할 때 Windows가 "PC 보호" 창을 띄울 수 있어요. **추가 정보 → 실행**을 누르면 돼요.
- 제거는 Windows 설정 → 앱에서 해요. 설정·시청 기록·번역 자막(`%APPDATA%\EnglishPlayer`, `%LOCALAPPDATA%\EnglishPlayer`)은 지워지지 않아요.

**포터블 zip** — 설치 없이 쓰려면 `EnglishPlayer-portable.zip`을 받아 압축을 풀고 `EnglishPlayer.exe`를 실행하세요.
`data` 폴더에 설정·기록·번역이 저장되니, 폴더째 옮기면 기록도 같이 옮겨져요. 자동 업데이트 대신 새 버전 알림만 떠요.

## 직접 빌드

```powershell
dotnet build -c Release
# 포터블 zip 만들기 (ffmpeg, yt-dlp 자동 다운로드)
powershell -ExecutionPolicy Bypass -File packaging\build-release.ps1
# 설치 파일 + 업데이트 피드 만들기 (Velopack: dotnet tool install -g vpk)
powershell -ExecutionPolicy Bypass -File packaging\pack-installer.ps1 -Version X.Y.Z
```

## 새 버전 내기

1. `EnglishPlayer.csproj`의 `<Version>`을 올리고 `CHANGELOG.md`에 내용을 적어요
2. 커밋한 뒤 태그를 올려요
   ```
   git tag vX.Y.Z
   git push --tags
   ```
3. GitHub Actions(`.github/workflows/release.yml`)가 설치 파일(`EnglishPlayer-Setup.exe`), Velopack 업데이트 피드(`releases.win.json`, `*.nupkg`), 포터블 zip을 만들어 Release에 올려요.
   설치 버전은 하루 한 번 새 버전을 확인해서 [업데이트] 한 번으로 바꿔 줘요 (설정에서 끌 수 있어요).

## 함께 들어 있는 도구

포터블 zip에는 다음 도구가 들어 있어요. 각 라이선스 파일은 `tools` 폴더에 있어요.

- [ffmpeg](https://ffmpeg.org/) — GPL (gyan.dev essentials 빌드)
- [yt-dlp](https://github.com/yt-dlp/yt-dlp) — The Unlicense

## 라이선스

MIT — [LICENSE](LICENSE)

단어장의 "일상 대화 빈도"에 쓰는 영어 단어 빈도 목록(`assets/freq_en.txt.gz`)은 [wordfreq](https://github.com/rspeer/wordfreq) 데이터에서 뽑은 것으로 CC BY-SA 4.0이에요 — [LICENSE-THIRD-PARTY.md](LICENSE-THIRD-PARTY.md)
