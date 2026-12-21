# G-303 keystroke latency (scaled check, not official)

Command: `Gerris.Bench typing --data-root DIR --runs N --keys K --json FILE -- Gerris <workspace>`.
The app is started with `GERRIS_BENCH_INPUT=K` and `GERRIS_BENCH_INPUT_FILE`. `InputLatencyProbe` opens the file,
then sends K raw `TextInputEvent`s to the editor's text area, one at a time, and exits after the last one.

What is measured: from raising the input event to the render-thread commit of the resulting edit
(`Compositor.RequestCommitAsync`). This is a LOWER bound of what the user sees. The pixels reach the display later,
after vsync and compositor time (up to one refresh interval) on top. The JSON records this as `"bound": "lower"`.

Scaled check (1 run, 50 keystrokes, load 138 on 14 cores, verdict `invalid`):
median 8.33 ms, p95 66.7 ms (target p95 ≤ 8 ms for the lower bound, methodology.md).

The p95 is from a loaded machine and was not repeated, so it is not a result. The official run needs 3 runs of
200+ keystrokes on a quiet machine. Frame and vsync time were not measured.
