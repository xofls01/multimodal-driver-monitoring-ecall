"""Unity + 차량 서버 + 실시간 모니터를 한 번에 켠다 (Windows).

    # Pi 카메라·아두이노로 실시간 (e-Call 브로커도 같은 Pi)
    py -B live_monitor\\start_all.py --pi-host 192.168.0.64

    # Pi 없이 녹화(E4 등)를 실시간처럼 재생해서 시험 (e-Call 없음)
    py -B live_monitor\\start_all.py --replay E4

각 프로그램은 새 콘솔 창에서 뜬다. 창은 프로그램이 끝나도 닫히지 않으니 오류를 읽을 수 있다.
- Unity: 이미 켜져 있으면 그대로 둔다. 꺼져 있으면 BasicDrivingStage1 씬으로 연다. Play는 직접 누른다.
- 차량 서버: --pi-host(또는 --ecall-broker)가 있으면 ecall_mqtt/run_vehicle_with_ecall.py, 없으면 Unity/python/vehicle_tcp_server.py.
- 실시간 모니터: live_monitor/run_live.py (모델용 Python). Pi 비밀번호는 그 창에서 입력한다.
`--` 뒤의 인수는 run_live.py 에 그대로 넘긴다. 예: `-- --no-response-stop 0`
표준 라이브러리만 쓴다.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import socket
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
MODEL_ROOT = REPO / 'driver-state-monitoring-system'
HOME = Path(os.environ.get('USERPROFILE', Path.home()))
DEFAULT_PROJECT = HOME / 'My project'
DEFAULT_LIVE_PYTHON = HOME / '.venvs' / 'driver-live' / 'Scripts' / 'python.exe'
UNITY_HUB_EDITORS = Path(os.environ.get('ProgramFiles', r'C:\Program Files')) / 'Unity' / 'Hub' / 'Editor'
SCENE = 'Assets/Stage1BasicVehicle/Scenes/BasicDrivingStage1.unity'
UNITY_PORT = 5001   # 차량 서버 ↔ Unity
MODEL_PORT = 5002   # 실시간 모니터 → 차량 서버


def build_parser() -> argparse.ArgumentParser:
    ap = argparse.ArgumentParser(description='Unity + 차량 서버 + 실시간 운전자 모니터를 한 번에 실행')
    src = ap.add_mutually_exclusive_group(required=True)
    src.add_argument('--pi-host', help='카메라·아두이노가 연결된 Pi 주소 (예: 192.168.0.64)')
    src.add_argument('--replay', metavar='ID', help='Pi 없이 녹화 재생: N, D3, E4, A_new (config/multimodal/system_pairs.json)')
    ap.add_argument('--ecall-broker', help='e-Call MQTT 브로커(Pi) 주소. 기본: --pi-host 와 같음, --replay 에서는 e-Call 없음')
    ap.add_argument('--no-ecall', action='store_true', help='e-Call 없이 기본 차량 서버(vehicle_tcp_server.py) 사용')
    ap.add_argument('--no-unity', action='store_true', help='Unity 는 켜지 않음 (직접 켠 경우)')
    ap.add_argument('--no-ecall-screen', action='store_true',
                    help='e-Call 수신 화면(브라우저)을 켜지 않음. 기본: e-Call 이 오면 브라우저가 열림')
    ap.add_argument('--unity-project', type=Path, default=DEFAULT_PROJECT, help=f'Unity 프로젝트 폴더 (기본: {DEFAULT_PROJECT})')
    ap.add_argument('--unity-exe', type=Path, help='Unity.exe 경로 (기본: 프로젝트 버전에 맞는 Hub 설치본)')
    ap.add_argument('--live-python', type=Path, default=DEFAULT_LIVE_PYTHON, help=f'모델용 Python (기본: {DEFAULT_LIVE_PYTHON})')
    ap.add_argument('--dry-run', action='store_true', help='실행할 명령만 출력')
    return ap


# ---------- Unity ----------

def unity_running() -> bool:
    out = subprocess.run(['tasklist', '/FI', 'IMAGENAME eq Unity.exe', '/NH'],
                         capture_output=True, text=True, errors='replace').stdout
    return 'Unity.exe' in out


def find_unity_exe(project: Path) -> Path:
    version = None
    pv = project / 'ProjectSettings' / 'ProjectVersion.txt'
    if pv.exists():
        m = re.search(r'm_EditorVersion:\s*(\S+)', pv.read_text(encoding='utf-8', errors='replace'))
        version = m.group(1) if m else None
    if version and (UNITY_HUB_EDITORS / version / 'Editor' / 'Unity.exe').exists():
        return UNITY_HUB_EDITORS / version / 'Editor' / 'Unity.exe'
    installed = sorted(UNITY_HUB_EDITORS.glob('*/Editor/Unity.exe'))
    if not installed:
        raise SystemExit(f'Unity.exe 를 찾지 못했습니다 ({UNITY_HUB_EDITORS}). --unity-exe 로 지정하세요.')
    print(f'[START] 프로젝트 버전 {version} 이 설치돼 있지 않아 {installed[-1].parent.parent.name} 로 엽니다.')
    return installed[-1]


def select_start_scene(project: Path) -> None:
    """Unity 는 시작할 때 Library/LastSceneManagerSetup.txt 의 씬을 연다 → 데모 씬으로 지정 (Unity 가 꺼져 있을 때만)."""
    if not (project / SCENE).exists():
        print(f'[START] {SCENE} 가 없어 씬은 바꾸지 않습니다 (Tools > Emergency Driving Demo > Create Stage 1 Scene).')
        return
    setup = project / 'Library' / 'LastSceneManagerSetup.txt'
    setup.parent.mkdir(exist_ok=True)
    setup.write_text('sceneSetups:\n'
                     f'- path: {SCENE}\n'
                     '  isLoaded: 1\n  isActive: 1\n  isSubScene: 0\n', encoding='utf-8')


def start_unity(args) -> None:
    project = args.unity_project
    if not (project / 'Assets').is_dir():
        raise SystemExit(f'Unity 프로젝트가 아닙니다: {project} (--unity-project 로 지정)')
    if unity_running():
        print('[START] Unity 가 이미 켜져 있어 그대로 둡니다. 씬이 BasicDrivingStage1 인지 확인하세요.')
        return
    exe = args.unity_exe or find_unity_exe(project)
    print(f'[START] Unity: {exe.parent.parent.name}, {project}')
    if args.dry_run:
        return
    select_start_scene(project)
    subprocess.Popen([str(exe), '-projectPath', str(project)], cwd=str(project),
                     creationflags=subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP)


# ---------- 콘솔 창 ----------

def open_console(title: str, cmd: list[str], env: dict | None, dry_run: bool) -> None:
    """새 콘솔 창에서 실행하고, 끝나도 창을 남겨 둔다(cmd /k)."""
    line = subprocess.list2cmdline(cmd)
    print(f'[START] {title}: {line}')
    if dry_run:
        return
    # cmd /s /k "<명령줄>" : 바깥 따옴표 한 쌍만 벗기므로 공백·한글 경로 따옴표가 유지된다.
    subprocess.Popen(f'cmd /s /k "title {title} && {line}"', cwd=str(REPO), env=env,
                     creationflags=subprocess.CREATE_NEW_CONSOLE)


def busy_ports(ports: tuple[int, ...]) -> list[int]:
    """이미 다른 차량 서버(5001)·모니터(5002)가 떠 있으면 새로 켠 쪽이 포트를 못 잡고, 모델 두 개가 CPU 를 나눠 느려진다."""
    # Windows 는 다른 프로그램이 0.0.0.0 에 묶여 있어도 127.0.0.1 바인딩이 성공하므로 둘 다 본다.
    busy = []
    for port in ports:
        for host in ('0.0.0.0', '127.0.0.1'):
            with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
                try:
                    s.bind((host, port))
                except OSError:
                    busy.append(port)
                    break
    return busy


def replay_inputs(clip: str) -> tuple[Path, Path]:
    pairs = json.loads((MODEL_ROOT / 'config/multimodal/system_pairs.json').read_text(encoding='utf-8'))['pairs']
    by_id = {p['id']: p for p in pairs}
    if clip not in by_id:
        raise SystemExit(f'--replay 는 {", ".join(by_id)} 중 하나입니다.')
    folder, video = MODEL_ROOT / by_id[clip]['biosignal_folder'], MODEL_ROOT / by_id[clip]['video']
    for p in (folder, video):
        if not p.exists():
            raise SystemExit(f'녹화 자료가 없습니다: {p}\n driver-runtime-assets.zip 을 driver-state-monitoring-system 에 푸세요.')
    return folder, video


def main(argv=None) -> int:
    if argv is None:
        argv = sys.argv[1:]
    passthrough: list[str] = []
    if '--' in argv:
        i = argv.index('--')
        argv, passthrough = argv[:i], argv[i + 1:]
    args = build_parser().parse_args(argv)

    if not args.live_python.exists():
        raise SystemExit(f'모델용 Python 이 없습니다: {args.live_python}\n live_monitor/README.md 의 "준비"를 따라 만드세요.')

    broker = None if args.no_ecall else (args.ecall_broker or args.pi_host)

    # 명령을 모두 만든 뒤(입력 확인 포함) 창을 연다 → 잘못된 인수로 일부만 뜨지 않게.
    # 차량 서버 (Unity 5001 ↔ 모델 5002). 표준 라이브러리 + paho-mqtt, 이 launcher 와 같은 Python.
    if broker:
        vehicle = [sys.executable, '-B', str(REPO / 'ecall_mqtt' / 'run_vehicle_with_ecall.py'),
                   '--ecall-broker', broker, '--model-port', str(MODEL_PORT)]
    else:
        vehicle = [sys.executable, '-B', str(REPO / 'Unity' / 'python' / 'vehicle_tcp_server.py'),
                   '--model-port', str(MODEL_PORT)]
    # 실시간 모니터 (모델용 Python)
    live = [str(args.live_python), '-B', str(HERE / 'run_live.py'), '--unity-port', str(MODEL_PORT)]
    if args.pi_host:
        live += ['--pi-host', args.pi_host]
    else:
        folder, video = replay_inputs(args.replay)
        live += ['--folder', str(folder), '--video', str(video)]
    live += passthrough
    env = dict(os.environ, PYTHONUTF8='1', PYTHONIOENCODING='utf-8')
    # e-Call 수신 화면 (폰 대신 브라우저). 정차 후 MSD 가 오면 브라우저 창이 열린다. paho-mqtt 필요(차량 서버와 같은 Python).
    screen = None
    if broker and not args.no_ecall_screen:
        screen = [sys.executable, '-B', str(REPO / 'ecall_mqtt' / 'ecall_screen.py'),
                  '--broker', broker, '--open-on-ecall']

    busy = busy_ports((UNITY_PORT, MODEL_PORT))
    if busy and not args.dry_run:
        raise SystemExit(f'포트 {", ".join(map(str, busy))} 를 이미 쓰고 있습니다 (5001 차량 서버, 5002 실시간 모니터).\n'
                         ' 먼저 켜 둔 차량 서버·모니터 창을 Ctrl+C 로 끄고 다시 실행하세요.')

    open_console('Vehicle server', vehicle, None, args.dry_run)
    open_console('Live monitor', live, env, args.dry_run)
    if screen:
        open_console('e-Call screen', screen, env, args.dry_run)

    if not args.no_unity:
        start_unity(args)

    print('\n[START] 다 켰습니다. Unity 에서 Play 를 누르세요.')
    if args.pi_host:
        print('        "Live monitor" 창에서 Pi 비밀번호를 입력해야 시작합니다.')
    print('        끝낼 때: 모니터 화면에서 q, 각 콘솔 창에서 Ctrl+C 후 창 닫기, Unity Stop.')
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
