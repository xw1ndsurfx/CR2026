"""Original, reproducible UI cues. No samples or third-party audio.

Run from the repository root with Python 3; writes only this versioned palette.
Mono PCM 16-bit / 44.1 kHz, softened transients and a -10 dB peak ceiling.
"""
from pathlib import Path
from array import array
import math
import wave

RATE = 44100
OUT = Path(__file__).resolve().parents[1] / 'Intersect.Client/resources/sounds/naval_expeditions'
# Bell notes evoke a ship's bell; lower harmonic notes mark departure/failure.
PALETTE = {
    'prepare': [(0, 392, .45), (.18, 523.25, .55)],
    'ready': [(0, 659.25, .28), (.12, 783.99, .33)],
    'depart': [(0, 196, .45), (.19, 293.66, .45), (.38, 392, .65)],
    'stage': [(0, 523.25, .35), (.13, 659.25, .35), (.26, 783.99, .48)],
    'complete': [(0, 392, .5), (.16, 523.25, .5), (.32, 659.25, .5), (.48, 783.99, .8)],
    'failed': [(0, 293.66, .5), (.25, 220, .6), (.48, 146.83, .65)],
    'reward': [(0, 783.99, .35), (.12, 987.77, .4), (.25, 1046.5, .65)],
}

def render(notes):
    duration = max(start + length for start, _, length in notes) + .06
    samples = [0.] * math.ceil(duration * RATE)
    for start, frequency, length in notes:
        offset = round(start * RATE)
        for n in range(round(length * RATE)):
            t = n / RATE
            envelope = min(1., t / .009) * math.exp(-4.8 * t / length) * min(1., (length - t) / .04)
            phase = 2 * math.pi * frequency * t
            bell = math.sin(phase) + .24 * math.sin(phase * 2.01) + .09 * math.sin(phase * 3.97)
            samples[offset+n] += bell * envelope
    peak = max(abs(s) for s in samples)
    return array('h', (round(s / peak * 10000) for s in samples))

if __name__ == '__main__':
    OUT.mkdir(parents=True, exist_ok=True)
    for name, notes in PALETTE.items():
        with wave.open(str(OUT / (name + '_v1.wav')), 'wb') as file:
            file.setparams((1, 2, RATE, 0, 'NONE', 'not compressed'))
            file.writeframes(render(notes).tobytes())
    print(f'{len(PALETTE)} original cues written to {OUT}')
