# Test data

Images and PDF files of other open source projects, unchanged. They are only used by the tests and are not part of
the NuGet package.

| Directory | Source | License |
|-----------|--------|---------|
| `jbig2`, `jpeg2000` | [SerenityOS](https://github.com/SerenityOS/serenity), `Tests/LibGfx/test-inputs/{jbig2,jpeg2000}`, commit `6a3a84a2a3e28f4b0f8f1a78a4b0de9fadeddb01` | BSD-2-Clause, see `LICENSE-SerenityOS.txt` |
| `pdf` | [pdf.js](https://github.com/mozilla/pdf.js), `test/pdfs`, commit `7d3ced35021fb72cc6838b9e1629fcd2e76fefdf` | Apache-2.0, see `LICENSE-pdf.js.txt` |

- `jbig2/bitmap*.jbig2` all decode to `jbig2/bitmap.bmp`; `jbig2/annex-h.jbig2` is the example of ITU-T T.88, annex H.
- `jpeg2000/ref*.png` are the originals of the JPEG 2000 files of the same size.
- Two JBIG2 files with very many symbols (1.9 MB) of the source directory were left out.
