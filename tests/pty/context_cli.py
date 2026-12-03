"""Exercise session-aware CLI execution against a local SSE model fixture."""
import fcntl
import http.server
import json
import os
import pty
import select
import signal
import struct
import subprocess
import tempfile
import termios
import threading
import time
from pathlib import Path

from approval_grid import frame

CLI = Path(__file__).resolve().parents[2] / "src/Auxim.Cli/bin/Release/net10.0/auxim.dll"
TOOLS = {"file_read", "file_write", "file_patch", "file_list", "file_search"}
UNSAFE_REVIEW = {"mouse-review": "\x1b[<0;4;4M", "control-review": "\x1b[49u",
                 "paste-review": "\x1b[200~1\r\x1b[201~"}
DENIED_PROMPTS = {"deny-three", *UNSAFE_REVIEW}
PROMPTS = {"write-one", "read-two", *DENIED_PROMPTS,
           "cancel-turn", "other-session", "resume-original", "//printf text > pasted.txt"}


def run(root, width, inline):
    home, workspace, temporary = (root / name for name in ("home", "workspace", "tmp"))
    for path in (home, workspace, temporary):
        path.mkdir(parents=True)
    requests, errors = [], []
    finish_stream = threading.Event()
    cancel_stream = threading.Event()

    class Model(http.server.BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def do_POST(self):
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            requests.append(body)
            messages = body["messages"]
            prompt = next(m["content"] for m in reversed(messages)
                          if m["role"] == "user" and m["content"] in PROMPTS)
            results = {m["tool_call_id"]: m["content"] for m in messages if m["role"] == "tool"}
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()

            def delta(value):
                self.wfile.write(("data: " + json.dumps({"choices": [{"delta": value}]}) + "\n\n").encode())
                self.wfile.flush()

            def call(index, identifier, name, args):
                delta({"tool_calls": [{"index": index, "id": identifier,
                                       "function": {"name": name, "arguments": json.dumps(args)}}]})

            try:
                assert body["stream"] and {tool["function"]["name"] for tool in body["tools"]} == TOOLS
                if prompt == "write-one" and not results:
                    call(0, "write-id", "file_write", {"path": "/workspace/shared.txt", "content": "durable"})
                    if width == 80 and not inline:
                        call(1, "temp-id", "file_write", {"path": "/tmp/private.txt", "content": "scratch"})
                elif prompt == "write-one":
                    assert "Wrote" in results["write-id"]
                    if width == 80 and not inline:
                        assert "Wrote" in results["temp-id"]
                        scratch, = temporary.glob("auxim-execution-*/private.txt")
                        assert scratch.read_text() == "scratch"
                    delta({"content": "written-answer"})
                elif prompt == "read-two" and not results:
                    call(0, "read-id", "file_read", {"path": "/workspace/shared.txt"})
                    call(1, "outside-id", "file_read", {"path": "/outside.txt"})
                    call(2, "hidden-id", "echo", {"text": "must not invoke Legacy"})
                elif prompt == "read-two":
                    assert results["read-id"] == "durable"
                    assert json.loads(results["outside-id"])["error"]
                    assert "not available in this execution" in results["hidden-id"]
                    delta({"content": "read-live"})
                    assert finish_stream.wait(12)
                    delta({"content": "-answer"})
                elif prompt in DENIED_PROMPTS and not results:
                    call(0, "deny-id", "file_write", {"path": "/workspace/denied.txt", "content": "forbidden"})
                elif prompt in DENIED_PROMPTS:
                    assert json.loads(results["deny-id"])["denied"]
                    if prompt == "deny-three":
                        assert "declined" in results["deny-id"]
                    delta({"content": prompt + "-answer"})
                elif prompt == "cancel-turn":
                    delta({"content": "cancel-live"})
                    assert cancel_stream.wait(12)
                else:
                    delta({"content": prompt + "-answer"})
                self.wfile.write(b"data: [DONE]\n\n")
                self.wfile.flush()
            except OSError:
                if prompt != "cancel-turn":
                    raise
            except Exception as error:
                errors.append(error)
                raise

    env = {key: value for key, value in os.environ.items() if not key.startswith("AUXIM_")}
    env.update(AUXIM_HOME=str(home), AUXIM_WORKSPACE=str(workspace), TMPDIR=str(temporary), AUXIM_API_KEY="fixture",
               TERM="xterm-256color", NO_COLOR="1")
    if inline:
        env["AUXIM_NO_ALT_SCREEN"] = "1"
    data = bytearray()
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Model) as server:
        (home / "config.json").write_text(json.dumps({"model": {
            "provider": "openai-compatible", "name": "fixture", "baseUrl": f"http://127.0.0.1:{server.server_port}/v1",
        }}))
        child, fd = pty.fork()
        if child == 0:
            fcntl.ioctl(0, termios.TIOCSWINSZ, struct.pack("HHHH", 24, width, 0, 0))
            os.chdir(workspace)
            os.execvpe("dotnet", ["dotnet", str(CLI), "--context"], env)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()

        def drain(seconds=.08):
            deadline = time.monotonic() + seconds
            while time.monotonic() < deadline and select.select([fd], [], [], .02)[0]:
                try:
                    chunk = os.read(fd, 65536)
                except OSError:
                    break
                data.extend(chunk)
                if b"\x1b[6n" in chunk:
                    os.write(fd, b"\x1b[23;1R")

        def wait_for(predicate):
            deadline = time.monotonic() + 12
            while not predicate():
                assert not errors, errors
                assert time.monotonic() < deadline, data[-2500:].decode(errors="replace")
                drain()

        def send(text):
            os.write(fd, text.encode())

        def output(text, start=0):
            wait_for(lambda: text.encode() in data[start:])

        def submit(text, expected):
            start = len(data)
            send(text + "\r")
            output(expected, start)
            return start

        def current():
            return (home / "current_session").read_text().strip()

        def saved(session):
            return json.loads((home / "sessions" / (session + ".json")).read_text())["messages"]

        def events(kind):
            log = home / "logs" / "agent.log"
            return [dict(field.split("=", 1) for field in line.split() if "=" in field)
                    for line in log.read_text().splitlines() if "kind=" + kind in line] if log.exists() else []

        try:
            output("auxim > " if inline else "Ask a question")
            output("Context")
            submit("/status", "execution")
            submit("/tools", "Global tool inventory")
            submit("  //printf blocked > blocked.txt", "Host commands (//)")
            submit('  /TOOL   "RuN"   echo text=blocked', "Direct tool execution")
            assert not requests and not events("tool.started") and not (workspace / "blocked.txt").exists()

            review = submit("write-one", "SAFETY REVIEW")
            output("Allow once", review)
            assert b"Always allow" not in data[review:]
            send("\r12\r10\r14\r19\r1\x1bOt\r")
            drain(.35)
            assert len(requests) == 1 and not (workspace / "shared.txt").exists()
            start = len(data)
            send("1\r")
            if width == 80 and not inline:
                output("SAFETY REVIEW", start)
                output("private.txt", start)
                send("1\r")
            output("written-answer", start)
            original = current()
            wait_for(lambda: len(saved(original)) == 2)
            assert not list(temporary.glob("auxim-execution-*"))
            assert (workspace / "shared.txt").read_text() == "durable"

            submit("deny-three", "SAFETY REVIEW")
            start = len(data)
            send("3\r")
            if inline or width < 48:
                output("Feedback for the model:", start)
            else:
                output("Feedback", start)
            send("declined\r")
            output("deny-three-answer", start)
            wait_for(lambda: len(saved(original)) == 4)
            assert not (workspace / "denied.txt").exists()

            if width == 80 and not inline:
                for prompt, unsafe in UNSAFE_REVIEW.items():
                    submit(prompt, "SAFETY REVIEW")
                    start = len(data)
                    send("1" + unsafe + "\r")
                    output(prompt + "-answer", start)
                    assert not (workspace / "denied.txt").exists()
                submit("read-two", "read-live")
                before_read = 2 * (2 + len(UNSAFE_REVIEW))
                assert len(saved(original)) == before_read
                finish_stream.set()
                output("read-live-answer")
                wait_for(lambda: len(saved(original)) == before_read + 2)
                request = next(r for r in requests if r["messages"][-1]["content"] == "read-two")
                assert [(m["role"], m["content"]) for m in request["messages"][1:]] == [
                    (m["role"], m["content"]) for m in saved(original)[:-1]]

                submit("cancel-turn", "cancel-live")
                os.kill(child, signal.SIGINT)
                output("Cancelled current turn")
                cancel_stream.set()
                assert len(saved(original)) == before_read + 2
                submit("/new OtherSession", "New Chat")
                submit("other-session", "other-session-answer")
                other = current()
                assert other != original and len(saved(other)) == 2
                start = len(data)
                send("\x1b[200~//printf text > pasted.txt\x1b[201~\r")
                wait_for(lambda: len(saved(other)) == 4)
                assert b"Host commands (//)" not in data[start:]
                assert not (workspace / "pasted.txt").exists()
                assert saved(other)[2]["content"] == "//printf text > pasted.txt"
                submit("/session", "Sessions")
                send(original + "\r")
                wait_for(lambda: current() == original)
                submit("resume-original", "resume-original-answer")
                wait_for(lambda: len(saved(original)) == before_read + 4)
                assert len(saved(other)) == 4
                assert [m["content"] for m in requests[-1]["messages"][1:-1]] == [m["content"] for m in saved(original)[:-2]]
                cells, _ = frame(data, width, 24)
                assert "Context" in cells[0] and "Main" in cells[0]

            wait_for(lambda: len(events("run.started")) == len(events("run.completed")) + len(events("run.failed")))
            started = events("run.started")
            terminal = events("run.completed") + events("run.failed")
            assert started and len(started) == len(terminal)
            assert len({e["run"] for e in started}) == len(started)
            assert len({e["run"] for e in terminal}) == len(terminal)
            assert {e["run"]: e["execution"] for e in started} == {e["run"]: e["execution"] for e in terminal}
            assert len({e["execution"] for e in started}) == len(started)
            failed = events("run.failed")
            if width == 80 and not inline:
                failure, = failed
                assert failure["outcome"] == "canceled" and failure["session"] == original
            else:
                assert not failed
            assert not (home / "approvals.json").exists()
            assert not list(temporary.glob("auxim-execution-*"))
            send("/exit\r")
            end = 0

            def exited():
                nonlocal end
                ended, end = os.waitpid(child, os.WNOHANG)
                return ended != 0

            wait_for(exited)
            assert os.waitstatus_to_exitcode(end) == 0
            drain()
            assert (b"\x1b[?1049l" in data) == (not inline)
            print(f"PASS Context CLI {'inline' if inline else 'alternate'} {width} columns", flush=True)
        finally:
            finish_stream.set()
            cancel_stream.set()
            try:
                if os.waitpid(child, os.WNOHANG)[0] == 0:
                    os.kill(child, signal.SIGKILL)
                    os.waitpid(child, 0)
            except ChildProcessError:
                pass
            os.close(fd)
            server.shutdown()
            thread.join()


if __name__ == "__main__":
    rejected = subprocess.run(["dotnet", str(CLI), "--context", "chat", "no"], capture_output=True, timeout=10)
    assert rejected.returncode == 1 and b"Usage: auxim --context" in rejected.stderr
    with tempfile.TemporaryDirectory(prefix="auxim-context-pty-") as directory:
        for width, inline in ((80, False), (32, False), (80, True)):
            run(Path(directory) / f"{width}-{inline}", width, inline)
