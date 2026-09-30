"""Is a local service answering?  A loopback-only HTTP health probe with a hard deadline.

check_health(port, path, marker, deadline) -> UP, UNHEALTHY, FOREIGN or DOWN. Never raises on a
network or parse problem.

  UP         HTTP 2xx, and the body is a JSON object whose "service" equals the marker
  UNHEALTHY  the marker is there but the status is not 2xx (an HTTP 500 from our own service:
             ours, and in trouble)
  FOREIGN    something answers, but it is not our service: a body without the marker, not JSON,
             or bytes that are not HTTP at all (a bad status line and the like)
  DOWN       no answer within the deadline, or the connection failed or was reset

Safety of the probe itself:
  - the host is always loopback (127.0.0.1); any other host is refused with ValueError
  - no proxy (the system proxy would otherwise be asked about 127.0.0.1) and no redirects
  - at most MAX_BODY bytes are read
  - the WHOLE probe, connect and read, is held to `deadline` seconds by a worker thread, so a
    peer that trickles bytes cannot stretch it. The thread is a daemon and never keeps the
    hook alive.
  - urllib is imported only when a probe really runs (about 95 ms), so the hook's other calls
    (a PreToolUse SendMessage, every prompt inside the quiet threshold) never pay for it.

On Windows a refused loopback connection does not fail at once: it takes close to a second, so a
dead service costs about the full deadline. That is why the probe runs only after a long gap.

A `fetch(url, timeout)` replacement (the self-test's stub) returns (status, body bytes) and may
raise OSError or TimeoutError (DOWN), Foreign (FOREIGN) or anything else (DOWN).
"""

import json
import threading

LOOPBACK = "127.0.0.1"
MAX_BODY = 4096

UP, UNHEALTHY, DOWN, FOREIGN = "up", "unhealthy", "down", "foreign"


class Foreign(Exception):
    """Something answered, but not with HTTP."""


def _fetch(url, timeout):
    """GET url -> (status, body). Imports urllib here, not at module load."""
    import http.client
    import urllib.error
    import urllib.request

    class NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, *args, **kwargs):
            return None

    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect())
    try:
        with opener.open(url, timeout=timeout) as response:
            return response.status, response.read(MAX_BODY + 1)
    except urllib.error.HTTPError as err:          # a real HTTP answer with a non-2xx status
        try:
            return err.code, err.read(MAX_BODY + 1)
        except Exception:
            return err.code, b""
    except http.client.HTTPException as err:       # BadStatusLine and friends: not HTTP
        raise Foreign(type(err).__name__)
    except urllib.error.URLError as err:
        if isinstance(err.reason, http.client.HTTPException):
            raise Foreign(type(err.reason).__name__)
        raise


def classify_answer(status, body, marker):
    """UP / UNHEALTHY / FOREIGN for an answered request."""
    try:
        value = json.loads(body.decode("utf-8")) if len(body) <= MAX_BODY else None
    except (ValueError, UnicodeDecodeError, RecursionError):
        return FOREIGN
    if not (isinstance(value, dict) and value.get("service") == marker):
        return FOREIGN
    return UP if isinstance(status, int) and 200 <= status < 300 else UNHEALTHY


def check_health(port, path, marker, deadline, fetch=None, host=LOOPBACK):
    """Probe http://127.0.0.1:<port><path>. `fetch(url, timeout)` replaces the network."""
    if host != LOOPBACK:
        raise ValueError("probe is loopback only")
    url = "http://%s:%d%s" % (host, int(port), path)
    fetch = fetch or _fetch
    box = {}

    def work():
        try:
            box["answer"] = fetch(url, deadline)
        except Foreign:
            box["foreign"] = True
        except BaseException:               # OSError, timeout, reset, anything: down
            box["down"] = True

    worker = threading.Thread(target=work, daemon=True)
    worker.start()
    worker.join(deadline)
    if worker.is_alive():
        return DOWN
    if box.get("foreign"):
        return FOREIGN
    answer = box.get("answer")
    if not (isinstance(answer, tuple) and len(answer) == 2 and isinstance(answer[1], bytes)):
        return DOWN
    return classify_answer(answer[0], answer[1], marker)


def self_test():
    """[failure, ...]. A stub replaces the network; the hang case really waits, briefly."""
    import time
    fails = []
    marker = "svc-x"
    good = b'{"service": "svc-x", "pid": 1}'

    def ret(status, body):
        return lambda url, timeout: (status, body)

    def raising(exc):
        def fn(url, timeout):
            raise exc
        return fn

    seen = []

    def spy(url, timeout):
        seen.append((url, timeout))
        return 200, good

    def hang(url, timeout):
        time.sleep(2.0)
        return 200, good

    cases = (
        ("up", ret(200, good), UP),
        ("up, 204 status class", ret(204, good), UP),
        ("our marker on HTTP 500", ret(500, good), UNHEALTHY),
        ("our marker on HTTP 503", ret(503, good), UNHEALTHY),
        ("HTTP 500 without the marker", ret(500, b"oops"), FOREIGN),
        ("HTTP 404 html", ret(404, b"<html>nf</html>"), FOREIGN),
        ("other service", ret(200, b'{"service": "something-else"}'), FOREIGN),
        ("html", ret(200, b"<html>hello</html>"), FOREIGN),
        ("json list", ret(200, b'[1, 2]'), FOREIGN),
        ("deeply nested json", ret(200, b"[" * 3000), FOREIGN),
        ("oversize body", ret(200, b'{"service": "svc-x", "pad": "' + b"a" * 10000 + b'"}'), FOREIGN),
        ("non-HTTP bytes (Foreign)", raising(Foreign("BadStatusLine")), FOREIGN),
        ("refused", raising(ConnectionRefusedError()), DOWN),
        ("reset", raising(ConnectionResetError()), DOWN),
        ("timeout", raising(TimeoutError()), DOWN),
        ("unexpected error", raising(RuntimeError("x")), DOWN),
        ("malformed stub answer", lambda url, timeout: "not a tuple", DOWN),
    )
    for name, fn, want in cases:
        got = check_health(18490, "/api/health", marker, 0.5, fetch=fn)
        if got != want:
            fails.append("probe %s: got %s, wanted %s" % (name, got, want))
    check_health(18490, "/api/health", marker, 0.5, fetch=spy)
    if seen != [("http://127.0.0.1:18490/api/health", 0.5)]:
        fails.append("probe url/timeout: %r" % (seen,))
    t0 = time.perf_counter()
    got = check_health(18490, "/api/health", marker, 0.3, fetch=hang)
    took = time.perf_counter() - t0
    if got != DOWN or took > 0.6:
        fails.append("probe deadline: got %s after %.2f s for a 0.3 s deadline" % (got, took))
    for bad in ("localhost", "0.0.0.0", "192.168.1.5", "::1", "example.test", ""):
        try:
            check_health(18490, "/api/health", marker, 0.3, fetch=ret(200, good), host=bad)
            fails.append("probe accepted non-loopback host %r" % bad)
        except ValueError:
            pass
    return fails
