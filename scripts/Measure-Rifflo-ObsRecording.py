import argparse
import itertools
import json
import subprocess
from pathlib import Path


def read_frames(ffmpeg, path, offset, skip, seconds):
    x, y = offset
    width, height = 144, 120
    args = [ffmpeg, "-v", "error", "-ss", str(skip), "-i", str(path), "-t", str(seconds),
            "-vf", f"crop={width}:{height}:{x}:{y}", "-fps_mode", "passthrough", "-pix_fmt", "gray",
            "-f", "rawvideo", "-"]
    frames = subprocess.check_output(args)
    size = width * height
    if len(frames) % size:
        raise ValueError("FFmpeg returned an incomplete frame")
    for start in range(0, len(frames), size):
        marker = start + 112 * width
        if frames[marker + 20] < 128:
            yield None
            continue
        count = 0
        for bit in range(12):
            count |= (frames[marker + 32 + 10 * bit] >= 128) << bit
        yield count


def main():
    parser = argparse.ArgumentParser(description="Count Rifflo WPF fixture frame IDs from an OBS recording.")
    parser.add_argument("recording", type=Path)
    parser.add_argument("--ffmpeg", default="ffmpeg", help="FFmpeg executable or path")
    parser.add_argument("--fps", type=int, choices=[30, 60], required=True, help="OBS video frame rate used for recording")
    parser.add_argument("--x", type=int, default=0, help="Browser source X in recording pixels, with even X and Y recommended")
    parser.add_argument("--y", type=int, default=0, help="Browser source Y in recording pixels")
    parser.add_argument("--skip", type=float, default=2, help="Seconds of recording to skip")
    parser.add_argument("--seconds", type=float, default=10, help="Requested duration to analyze")
    args = parser.parse_args()
    if args.seconds < 10 or args.skip < 0 or args.x < 0 or args.y < 0:
        parser.error("Use at least 10 seconds, with nonnegative skip and source coordinates")
    frames = list(read_frames(args.ffmpeg, args.recording, (args.x, args.y), args.skip, args.seconds))
    window_seconds = len(frames) / args.fps
    if abs(window_seconds - args.seconds) > 1 / args.fps:
        raise ValueError(f"Expected {args.seconds} seconds at {args.fps} FPS; got {len(frames)} frames. Check recording duration and FPS.")
    visible = [count for count in frames if count is not None]
    repeats = sum(a == b and a is not None for a, b in zip(frames, frames[1:]))
    max_hold = max(len(list(run)) for _, run in itertools.groupby(frames))
    steps = [(b - a) % 4096 for a, b in zip(visible, visible[1:])]
    distinct_markers = int(bool(visible)) + sum(0 < step <= 2048 for step in steps)
    distinct_per_second = distinct_markers / window_seconds
    result = {
        "recorded_frames": len(frames), "seconds": window_seconds, "output_fps": args.fps,
        "frames_without_marker": len(frames) - len(visible), "distinct_markers": distinct_markers,
        "distinct_per_second": round(distinct_per_second, 3),
        "repeated_adjacent_frames_percent": round(repeats / len(frames) * 100, 3),
        "longest_held_or_blank_frame_run_milliseconds": round(max_hold * 1000 / args.fps, 3),
        "counter_reset_or_backward_steps": sum(step > 2048 for step in steps),
        "minimum_distinct_per_second": 0.90 * args.fps,
        "meets_distinct_frame_threshold": distinct_per_second >= args.fps * 0.90,
    }
    print(json.dumps(result, indent=2))
    return int(not result["meets_distinct_frame_threshold"] or bool(result["frames_without_marker"]) or bool(result["counter_reset_or_backward_steps"]))


if __name__ == "__main__":
    raise SystemExit(main())
