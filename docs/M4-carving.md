# M4 — File carving (namespace OpenSalvage.Core.Carving)
Files (yours only): `src/OpenSalvage.Core/Carving/{Carver.cs, CarveSignatures*.cs}` (split signature families into several files).
Carving finds files by content when file-system metadata is gone. The scan engine (M5) calls `TryCarve(devicePos, head)` for
every sector-aligned position that is not all zeros; `head` holds the bytes starting at devicePos (at least
min(4096, bytes to device end), usually much more). Return a hit only if a supported file STARTS exactly at devicePos.

## Contract
- `TryCarve` is the hot path (called up to billions of times): reject in a few nanoseconds. Dispatch with a 256-entry table
  keyed by head[0] (plus a few fixed-offset checks, e.g. ISO-BMFF "ftyp"/"moov"/"mdat"/"free"/"wide"/"skip" at bytes 4..7,
  "ustar" at 257). Only after a magic match do the structural validation and size determination.
- Size determination may read more data through `disk.Read` (use a reused buffer per Carver instance; Carver is used from one
  thread). Bound every walk by the type's MaxSize and the device end. Never allocate from on-disk sizes without caps.
- `CarveHit.Size` ≤ min(MaxSize, disk.Length − devicePos). `SizeIsExact` = true only when the size came from the file's own
  structure (footer found, chunk/atom walk completed, header length field validated). Unknown size → return a sensible maximum
  (the engine trims it when the next file header is found) with SizeIsExact = false.
- Validate structure enough to keep false positives very low (e.g. JPEG: FFD8FF then a valid marker segment sequence;
  PNG: IHDR CRC-valid; ZIP: local header fields sane; MP3 without ID3: ≥ 3 consecutive valid frames).
- `enabledExtensions` (null = all): skip disabled types; for families decided after inspection (OLE2 → doc/xls/ppt/msg/msi,
  ZIP → docx/xlsx/pptx/odt/ods/odp/epub/jar/apk/zip, ISO-BMFF → mp4/mov/m4a/3gp/heic/avif/cr3) check after deciding.
- `TimestampUtc`: optional (e.g. JPEG EXIF DateTimeOriginal); nice to have, not required.
- `SupportedTypes`: one entry per extension you can produce (for the UI type picker), with description and category.

## Required types and size strategy (MaxSize in parentheses)
Images: jpg (EXIF/JFIF/raw; walk segments to SOS, then scan entropy data for FFD9 not followed by a stuffed byte, handle
  restart markers and embedded thumbnails; 128 MiB) · png (chunk walk to IEND; 256 MiB) · gif (block walk to 0x3B; 64 MiB) ·
  bmp (size field, validated vs dimensions; 256 MiB) · tif/tiff (II*\0 / MM\0*: walk IFDs, size = max offset+length of
  IFD/strips/tiles/values; 512 MiB) · cr2 (TIFF + "CR" @8) · nef/arw/dng/orf ("IIRO") /rw2 ("IIU\0") /pef (TIFF-based raws:
  decide by Make/Model tag or magic; 256 MiB) · raf ("FUJIFILMCCD-RAW"; offsets in header) · webp (RIFF WEBP) · heic/heif/avif/cr3
  (ISO-BMFF brands) · ico/cur (00 00 01|02 00, validate directory entries, size = max(offset+size); 4 MiB) · psd ("8BPS", walk
  sections; 2 GiB) · svg ("<?xml"/"<svg" text, ends at "</svg>"; 32 MiB) · jp2 ("\0\0\0\x0CjP  \r\n\x87\n", box walk) · xcf ("gimp xcf ") ·
  eps/ps ("%!PS-Adobe", ends at "%%EOF") · wmf (D7 CD C6 9A) · emf (EMR_HEADER, size @48).
Video: mp4/m4v/mov/3gp/3g2 (ISO-BMFF top-level atom walk: sizes incl. 64-bit largesize, stop at an invalid atom; brand from ftyp;
  QuickTime files may start with moov/mdat/wide/free without ftyp; 64 GiB) · avi (RIFF AVI , RIFF size + chained AVIX RIFFs) ·
  mkv/webm (EBML 1A45DFA3, DocType; Segment size; unknown-size segments → walk top-level elements; 64 GiB) · wmv/asf (ASF header
  GUID 3026B275-8E66-CF11-A6D9-00AA0062CE6C; File Properties object file size) · flv ("FLV\x01", tag walk) · mpg/vob (00 00 01 BA,
  pack walk until 00 00 01 B9 or invalid) · ts (0x47 every 188 bytes for ≥ 8 packets) · mts/m2ts (0x47 at 4, every 192 bytes) ·
  swf (FWS/CWS/ZWS, length @4).
Audio: mp3 (ID3v2 header size + frame walk, or ≥ 3 valid frames; optional ID3v1 "TAG" trailer; 1 GiB) · wav/aiff (RIFF WAVE /
  FORM AIFF|AIFC) · flac (fLaC + metadata blocks, then frame sync walk or until next non-frame data) · ogg/opus/ogv (OggS page walk
  with CRC check, stop at a page with EOS flag or invalid page; codec from first packet) · m4a (ISO-BMFF) · wma (ASF) · mid
  (MThd + MTrk chunk walk) · amr ("#!AMR\n") · ape ("MAC ").
Documents: pdf (%PDF-; size = after the LAST "%%EOF" (+EOL) before the next file start or MaxSize; scan forward in 1 MiB
  blocks; 1 GiB) · doc/xls/ppt/msg/msi/vsd/pub (OLE2 D0CF11E0A1B11AE1: sector size from header, read FAT sectors listed in the
  DIFAT, size = (highest used sector + 2)·sectorSize; subtype from root directory entry names: "WordDocument", "Workbook"/"Book",
  "PowerPoint Document", "__substg1.0_" → msg, "VisioDocument", "Quill" → pub, MSI root CLSID 000C1084-… → msi; 2 GiB) ·
  zip family (PK\3\4: walk local headers or find the End Of Central Directory (PK\5\6) with comment length matching; ZIP64
  aware; subtype by entry names: "[Content_Types].xml" + "word/" → docx, "xl/" → xlsx, "ppt/" → pptx; "mimetype" content →
  odt/ods/odp/epub; "META-INF/MANIFEST.MF" → jar; "AndroidManifest.xml" → apk; else zip; 8 GiB) · rtf ("{\rtf", brace matching) ·
  xps (zip with "FixedDocSeq.fdseq") · djvu ("AT&TFORM", size @8 BE) · chm ("ITSF", size from header) · mobi ("BOOKMOBI" @60).
Archives: rar (Rar!\x1A\x07\x00 v4 block walk / Rar!\x1A\x07\x01\x00 v5 vint header walk, to end-of-archive block) ·
  7z (37 7A BC AF 27 1C: 32 + next header offset + next header size, CRC-validated start header) · gz (1F 8B 08: header flags;
  size unknown → SizeIsExact false; 4 GiB) · bz2 ("BZh1".."BZh9" + 31 41 59 26 53 59) · xz (FD 37 7A 58 5A 00 … footer "YZ") ·
  zst (28 B5 2F FD) · tar ("ustar" @257: walk 512-byte headers with valid checksums to two zero blocks) · cab ("MSCF", size u32@8) ·
  iso (sector with 01 "CD001" @1 at offset 0x8000 from devicePos; volume space size u32@0x8050 × logical block size u16@0x8080).
Email/DB: pst/ost ("!BDN", Unicode file size u64@0xB8 / ANSI u32@0xA8) · eml (header lines "Received:", "Return-Path:",
  "From:", "Message-ID:", "MIME-Version:" — text until a NUL/non-text block; 256 MiB) · sqlite ("SQLite format 3\0", page size
  u16 BE@16 (1 = 65536) × page count u32 BE@28 when version-valid-for u32@92 == change counter u32@24) · mdb/accdb
  ("\0\1\0\0Standard Jet DB"/"Standard ACE DB"; page size 2048/4096, size unknown) · kdbx (03 D9 A2 9A 67 FB 4B B5).
Executables: exe/dll/sys (MZ + PE\0\0 at e_lfanew; size = max(PointerToRawData + SizeOfRawData) over sections, plus the
  certificate table (data directory 4 is a FILE offset) if it extends further; dll/sys from characteristics/subsystem) · elf
  (7F ELF; max of section/program header table ends and segment file ranges) · class (CAFEBABE + plausible version; size unknown).
Other: ttf/otf (00 01 00 00 / OTTO: table directory, size = max(offset+length)) · woff/woff2 (length field) · torrent ("d8:announce")
  · lnk (4C 00 00 00 01 14 02 00 …) · regf (registry hive, "regf" + hive bins size u32@0x28 + 4096) · evtx ("ElfFile\0") · blend
  ("BLENDER") · dwg ("AC10") · vmdk ("KDMV", capacity/grain info) · vhd footer-based skip OK.
Text (lower priority, only when clearly text): html ("<!DOCTYPE html", "<html"), xml ("<?xml " not svg), json is NOT carved.
Text ends at the first sector containing NUL bytes or > 5% non-text bytes (UTF-8/ASCII); max 64 MiB.

Write the type registry so that adding a type is one table entry + one size function. Group the code into
several files (images, video/audio, documents/archives, misc). Aim for correctness over breadth if you must cut — but cover at
least everything listed for images, video, audio, pdf, OLE2, zip family, rar, 7z, exe, sqlite, mp3.
