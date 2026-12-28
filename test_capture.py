"""Use a private PulseAudio null sink to verify capture without a physical mic."""
import io
import math
import os
import struct
import subprocess
import time
import wave

from audio import Recorder


def pulse(*args):
    return subprocess.check_output(["pactl", *args], text=True).strip()


if __name__ == "__main__":
    name = f"ptt_test_{os.getpid()}"
    old_sink = pulse("get-default-sink")
    old_source = pulse("get-default-source")
    module = pulse("load-module", "module-null-sink", "sink_name=" + name)
    try:
        os.environ["PULSE_SOURCE"] = name + ".monitor"
        assert os.environ["PULSE_SOURCE"] in pulse("list", "short", "sources")
        assert pulse("get-default-sink") == old_sink
        assert pulse("get-default-source") == old_source
        data = b"".join(struct.pack("<h", int(8000 * math.sin(i * math.pi / 16)))
                        for i in range(9600))
        rec = Recorder()
        try:
            time.sleep(.15)
            subprocess.run(["pacat", "--playback", "-d", name, "--rate=16000", "--channels=1",
                            "--format=s16le", "--latency-msec=30"], input=data, check=True, timeout=4)
            wav = rec.stop()
        except BaseException:
            rec.cancel()
            raise
        with wave.open(io.BytesIO(wav)) as stream:
            assert (stream.getnchannels(), stream.getsampwidth(), stream.getframerate()) == (1, 2, 16000)
            samples = stream.readframes(stream.getnframes())
            assert sum(abs(v) > 500 for v, in struct.iter_unpack("<h", samples)) > 2000
            print("synthetic capture ok", stream.getnframes())
    finally:
        pulse("unload-module", module)
