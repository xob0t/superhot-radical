// Single-level DXT encoding for the browser. Adapted from xob0t/mrb-radical's and
// xob0t/rubinite-radical's web/dxt.js (MIT, (c) 2026 xob0t).
// Matches tools/texture_codecs.py (etcpak 0.9.15 scalar RGB and alpha, BSD-3-Clause, (c) Bartosz Taudul)
// and Radical's subst.bc1a_encode (MIT, (c) 2026 xob0t) one 4x4 block at a time.
// Keeping the scratch space block-sized avoids full-frame NumPy temporaries in WASM.
const colorIndex = [1, 3, 2, 0];
const alphaIndex = [1, 7, 6, 5, 4, 3, 2, 0];

function rgb565(r, g, b) {
  return ((r & 248) << 8) | ((g & 252) << 3) | (b >> 3);
}

function rounded565(p, i) {
  return (Math.round(p[i] * 31 / 255) << 11) | (Math.round(p[i + 1] * 63 / 255) << 5)
    | Math.round(p[i + 2] * 31 / 255);
}

function expand(palette, i, color) {
  const r = color >> 11, g = (color >> 5) & 63, b = color & 31;
  palette[i] = (r << 3) | (r >> 2);
  palette[i + 1] = (g << 2) | (g >> 4);
  palette[i + 2] = (b << 3) | (b >> 2);
}

function distance(p, i, palette, j) {
  const r = p[i] - palette[j], g = p[i + 1] - palette[j + 1], b = p[i + 2] - palette[j + 2];
  return r * r + g * g + b * b;
}

// A DXT1A block with any transparent pixels uses three colors. Keep the
// first extremum on ties, including pixel zero for an entirely clear block.
function transparentBlock(p, palette, out, offset) {
  let low = 65536, high = -1, dark = 0, light = 0;
  for (let i = 0; i < 64; i += 4) {
    if (p[i + 3] < 128) continue;
    const y = 77 * p[i] + 150 * p[i + 1] + 29 * p[i + 2];
    if (y < low) { low = y; dark = i; }
    if (y > high) { high = y; light = i; }
  }
  const a = rounded565(p, dark), b = rounded565(p, light);
  const c0 = Math.min(a, b), c1 = Math.max(a, b);
  out.setUint32(offset, c0 | (c1 << 16), true);
  expand(palette, 0, c0);
  expand(palette, 3, c1);
  for (let j = 0; j < 3; ++j) palette[j + 6] = (palette[j] + palette[j + 3]) >> 1;
  let bits = 0;
  for (let i = 0; i < 64; i += 4) {
    let index = 3;
    if (p[i + 3] >= 128) {
      const d0 = distance(p, i, palette, 0);
      const d1 = distance(p, i, palette, 3);
      const d2 = distance(p, i, palette, 6);
      index = d0 <= d1 && d0 <= d2 ? 0 : d1 <= d2 ? 1 : 2;
    }
    bits |= index << (i / 2);
  }
  out.setUint32(offset + 4, bits, true);
}

function alphaBlock(p, lo, hi, out, offset) {
  if (lo === hi) {
    out.setUint32(offset, hi, true);
    out.setUint32(offset + 4, 0, true);
    return;
  }
  const scale = Math.floor(65536 / (1 + hi - lo));
  // Pack the 48 selector bits as two groups of eight pixels.
  let first = 0, second = 0;
  for (let i = 0; i < 8; i++) {
    first |= alphaIndex[((p[4 * i + 3] - lo) * scale) >> 13] << (3 * i);
    second |= alphaIndex[((p[4 * i + 35] - lo) * scale) >> 13] << (3 * i);
  }
  out.setUint32(offset, hi | (lo << 8) | (first << 16), true);
  out.setUint32(offset + 4, (first >>> 16) | (second << 8), true);
}

export function encodeBlocks(rgba, width, height, format, bytes) {
  const dxt5 = format === 'DXT5';
  if ((width | height) & 3 || rgba.length !== width * height * 4
      || bytes.length !== width * height / (dxt5 ? 1 : 2)
      || !['DXT1', 'DXT1A', 'DXT5'].includes(format)) throw new Error('Invalid DXT buffer or format');
  const out = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  const p = new Uint8Array(64), palette = new Uint8Array(9);
  let offset = 0;
  for (let y = 0; y < height; y += 4) {
    for (let x = 0; x < width; x += 4) {
      let r0 = 255, g0 = 255, b0 = 255, a0 = 255;
      let r1 = 0, g1 = 0, b1 = 0, a1 = 0;
      for (let i = 0; i < 16; i++) {
        const j = ((y + (i >> 2)) * width + x + (i & 3)) * 4;
        const r = rgba[j], g = rgba[j + 1], b = rgba[j + 2], a = rgba[j + 3];
        p[i * 4] = r; p[i * 4 + 1] = g; p[i * 4 + 2] = b; p[i * 4 + 3] = a;
        r0 = Math.min(r0, r); g0 = Math.min(g0, g); b0 = Math.min(b0, b); a0 = Math.min(a0, a);
        r1 = Math.max(r1, r); g1 = Math.max(g1, g); b1 = Math.max(b1, b); a1 = Math.max(a1, a);
      }
      if (dxt5) {
        alphaBlock(p, a0, a1, out, offset);
        offset += 8;
      }
      if (format === 'DXT1A' && a0 < 128) {
        transparentBlock(p, palette, out, offset);
      } else if (rgb565(r0, g0, b0) === rgb565(r1, g1, b1)) {
        out.setUint32(offset, rgb565(r0, g0, b0) << 16, true);
        out.setUint32(offset + 4, 0x55555555, true);
      } else {
        const dr = (r1 - r0) >> 4, dg = (g1 - g0) >> 4, db = (b1 - b0) >> 4;
        const lo = rgb565(r0 + dr, g0 + dg, b0 + db);
        const hi = rgb565(r1 - dr, g1 - dg, b1 - db);
        const min = r0 + g0 + b0;
        const scale = Math.min(65535, Math.floor(262144 / (r1 + g1 + b1 - min + 1)));
        let bits = 0;
        for (let i = 0; i < 64; i += 4) {
          const sum = p[i] + p[i + 1] + p[i + 2] - min;
          bits |= colorIndex[(sum * scale) >> 16] << (i / 2);
        }
        out.setUint32(offset, hi | (lo << 16), true);
        out.setUint32(offset + 4, bits, true);
      }
      offset += 8;
    }
  }
}

// Both views borrow contiguous buffers in the worker's Pyodide heap.
export function encode(rgba, width, height, format, output) {
  const src = rgba.getBuffer('u8');
  try {
    const dst = output.getBuffer('u8');
    try {
      encodeBlocks(src.data, width, height, format, dst.data);
    } finally {
      dst.release();
    }
  } finally {
    src.release();
  }
}

/*
etcpak, an extremely fast ETC compression utility (https://github.com/wolfpld/etcpak)

Copyright (c) 2013-2026, Bartosz Taudul <wolf@nereid.pl>
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:
    * Redistributions of source code must retain the above copyright
      notice, this list of conditions and the following disclaimer.
    * Redistributions in binary form must reproduce the above copyright
      notice, this list of conditions and the following disclaimer in the
      documentation and/or other materials provided with the distribution.
    * Neither the name of the <organization> nor the
      names of its contributors may be used to endorse or promote products
      derived from this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL <COPYRIGHT HOLDER> BE LIABLE FOR ANY
DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND
ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
*/
