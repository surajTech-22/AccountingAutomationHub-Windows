using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AccountingAutomationHub.Desktop.Services;

/// <summary>
/// Production Bank-image recognition bridge.
///
/// This service is the production raw-recognition bridge. It does not execute any external OCR
/// worker, verification, rebuild or GUI script.
/// It calls the already-installed external Python runtime + PaddleOCRVL package and the
/// already-installed llama.cpp/GGUF files directly. The result of this stage is raw OCR
/// page JSON only. All document grouping, ordering and financial verification belongs to
/// Accounting Automation Hub and runs after recognition.
/// </summary>
internal sealed class BankImageOcrRecognitionService
{
    private static readonly SemaphoreSlim GlobalRecognitionGate = new(1, 1);
    private static readonly object WarmServerGate = new();
    private static WarmLlamaServerLease? _warmServer;

    static BankImageOcrRecognitionService()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownWarmServer();
    }

    private const string RecognitionPython = """
import gc, json, os, sys, time, traceback
from pathlib import Path

manifest_path = Path(sys.argv[1])
raw_root = Path(sys.argv[2])
status_path = Path(sys.argv[3])
server_url = sys.argv[4]
cpu_threads = int(sys.argv[5])
model_profile = Path(sys.argv[6])
result_path = Path(sys.argv[7])

raw_root.mkdir(parents=True, exist_ok=True)
os.environ['USERPROFILE'] = str(model_profile)
os.environ['HOME'] = str(model_profile)
os.environ['XDG_CACHE_HOME'] = str(model_profile / '.cache')
os.environ.setdefault('PYTHONUTF8', '1')
# AAH production resource policy: OCR must not monopolize the workstation.
# Limit every common numerical backend before Paddle imports its native libraries.
os.environ['OMP_NUM_THREADS'] = str(cpu_threads)
os.environ['MKL_NUM_THREADS'] = str(cpu_threads)
os.environ['NUMEXPR_NUM_THREADS'] = str(cpu_threads)
os.environ['FLAGS_paddle_num_threads'] = str(cpu_threads)
os.environ['OPENBLAS_NUM_THREADS'] = '1'
os.environ['VECLIB_MAXIMUM_THREADS'] = str(cpu_threads)

def status(stage, message, **extra):
    payload = {
        'stage': stage,
        'message': message,
        'updated_at': time.strftime('%Y-%m-%d %H:%M:%S'),
        **extra,
    }
    tmp = status_path.with_suffix('.tmp')
    tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding='utf-8')
    os.replace(tmp, status_path)
    print(f'AAH-PROD-OCR|{stage}|{message}', flush=True)

def result_json(res):
    data = getattr(res, 'json', None)
    if callable(data):
        data = data()
    if isinstance(data, dict) and isinstance(data.get('res'), dict):
        data = data['res']
    return data if isinstance(data, dict) else None

def _summary_visible(data):
    import re
    blocks = data.get('parsing_res_list', [])
    raw_text = '\n'.join(str(b.get('block_content', '')) for b in blocks if isinstance(b, dict))
    plain_text = re.sub(r'<[^>]+>', ' ', raw_text)
    upper_text = re.sub(r'\s+', ' ', plain_text).upper()
    # Do not claim that a summary exists from inferred transaction totals or a
    # header-only row with missing numeric controls. Verify both the six printed
    # control headings and actual printed numbers/decimals in the summary block.
    matches = list(re.finditer(
        r'(?:STATEMENT\s+SUMMARY|\b(?:OPENING|OPE|OP\.?)\s+BAL(?:ANCE)?\b|\bBROUGHT\s+(?:FORWARD|FWD)\b)',
        upper_text))
    if not matches:
        return False
    tail = upper_text[matches[-1].start():]
    has_labels = (
        any(k in tail for k in ('OPENING BAL', 'OPE BAL', 'OP BAL', 'OP. BAL', 'BROUGHT FORWARD', 'BROUGHT FWD')) and
        ('DR COUNT' in tail or 'DEBIT COUNT' in tail) and
        ('CR COUNT' in tail or 'CREDIT COUNT' in tail) and
        ('DEBITS' in tail or 'TOTAL DEBIT' in tail) and
        ('CREDITS' in tail or 'TOTAL CREDIT' in tail) and
        any(k in tail for k in ('CLOSING BAL', 'CLO BAL', 'CL BAL', 'CL. BAL'))
    )
    if not has_labels:
        return False
    nums = re.findall(r'\d+(?:,\d+)*(?:\.\d{1,2})?', tail)
    decs = re.findall(r'\d+(?:,\d+)*\.\d{1,2}', tail)
    return len(nums) >= 4 and len(decs) >= 2

def _has_non_blank_ink(image_path, min_ratio=0.003):
    try:
        from PIL import Image
        import numpy as np
        with Image.open(str(image_path)) as im:
            g = np.asarray(im.convert('L'))
        if g.size == 0:
            return False
        dark_ratio = float((g < 210).mean())
        return dark_ratio >= min_ratio
    except Exception:
        return True

def _has_summary_clue(data):
    import re
    if not isinstance(data, dict):
        return False
    blocks = data.get('parsing_res_list', [])
    raw_text = '\n'.join(str(b.get('block_content', '')) for b in blocks if isinstance(b, dict))
    plain_text = re.sub(r'<[^>]+>', ' ', raw_text)
    upper_text = re.sub(r'\s+', ' ', plain_text).upper()
    # Explicit end-of-statement / closing summary clues ONLY (never Opening Balance alone,
    # which appears on Page 1 of almost every multi-page bank statement).
    if re.search(r'(?:STATEMENT\s+SUMMARY|END\s+OF\s+STATEMENT|\bCLOSING\s+BAL|\bCLO\.?\s+BAL|\bCL\.?\s+BAL|\bDR\s+COUNT|\bCR\s+COUNT|\bTOTAL\s+DEBIT|\bTOTAL\s+CREDIT)', upper_text):
        return True
    # Do not treat a clearly marked Page 1 (e.g. "Page 1" / "Page No: 1") of a multi-page
    # statement as a closing summary candidate unless an explicit closing clue appeared above.
    if re.search(r'\bPAGE\s*(?:NO\.?\s*)?[:#-]?\s*1\b', upper_text) and not re.search(r'\bPAGE\s*(?:NO\.?\s*)?[:#-]?\s*1\s*(?:OF|/)\s*1\b', upper_text):
        return False
    detector = data.get('layout_det_res', {})
    layout_h = max(1, int(data.get('height', 0) or 0))
    bottoms = [
        box.get('coordinate', [0, 0, 0, 0])[3] / layout_h
        for box in detector.get('boxes', [])
        if isinstance(box, dict) and box.get('label') == 'table'
        and len(box.get('coordinate', [])) == 4
    ]
    if bottoms and max(bottoms) < 0.84:
        return True
    return False

def _needs_neural_unwarp_gray(img):
    # Fast (<15ms) flatness detector: skip expensive CPU UVDoc dewarp ONLY on
    # genuinely flat screenshots/flatbed scans (median skew <= 1.0 deg and >= 75%
    # lines within 1.5 deg of horizontal/vertical). Keeps UVDoc for tilted/curved
    # mobile camera scans (even when wrapped in OKEN/CamScanner PDFs).
    try:
        import math
        import cv2
        import numpy as np
        if img is None or img.size == 0:
            return True
        h, w = img.shape[:2]
        scale = min(1.0, 900.0 / float(max(h, w, 1)))
        if scale < 1.0:
            img = cv2.resize(img, (max(1, int(round(w * scale))), max(1, int(round(h * scale)))), interpolation=cv2.INTER_AREA)
        sh, sw = img.shape[:2]
        edges = cv2.Canny(img, 50, 150)
        lines = cv2.HoughLinesP(
            edges, 1, np.pi / 180.0,
            threshold=max(40, int(min(sh, sw) * 0.08)),
            minLineLength=max(40, int(min(sh, sw) * 0.12)),
            maxLineGap=15,
        )
        if lines is None or len(lines) < 4:
            border_std = float(np.mean([
                np.std(img[:8, :]), np.std(img[-8:, :]),
                np.std(img[:, :8]), np.std(img[:, -8:])
            ]))
            return border_std > 12.0
        devs = []
        ortho = 0
        skewed = 0
        for x1, y1, x2, y2 in lines[:, 0]:
            ang = abs(math.degrees(math.atan2(float(y2 - y1), float(x2 - x1))))
            dev = min(ang, abs(90.0 - ang), abs(180.0 - ang))
            if dev <= 15.0:
                devs.append(dev)
                if dev <= 1.5:
                    ortho += 1
                else:
                    skewed += 1
        total_l = ortho + skewed
        if total_l >= 4 and float(np.median(devs)) <= 1.0 and (ortho / float(total_l)) >= 0.75:
            return False
        return True
    except Exception:
        return True

def _needs_neural_unwarp(image_path):
    try:
        import cv2
        img = cv2.imread(str(image_path), cv2.IMREAD_GRAYSCALE)
        return _needs_neural_unwarp_gray(img)
    except Exception:
        return True

def _pdf_needs_neural_unwarp(pdf_path):
    try:
        import numpy as np
        import pypdfium2 as pdfium
        pdf = pdfium.PdfDocument(str(pdf_path))
        try:
            if len(pdf) == 0:
                return False
            pil_im = pdf[0].render(scale=1.5).to_pil().convert('L')
            arr = np.asarray(pil_im)
            return _needs_neural_unwarp_gray(arr)
        finally:
            pdf.close()
    except Exception:
        return False

def _prepare_source_image(source, prep_dir, max_edge):
    if max_edge <= 0:
        return source
    try:
        from PIL import Image, ImageOps
        with Image.open(str(source)) as im:
            im = ImageOps.exif_transpose(im)
            w, h = im.size
            if max(w, h) <= max_edge:
                return source
            ratio = float(max_edge) / float(max(w, h))
            nw = max(1, int(round(w * ratio)))
            nh = max(1, int(round(h * ratio)))
            prep_dir.mkdir(parents=True, exist_ok=True)
            out_p = prep_dir / f'{source.stem}_{abs(hash(str(source))) % 100000:05d}.png'
            resized = im.resize((nw, nh), Image.Resampling.LANCZOS)
            resized.save(str(out_p))
            return out_p
    except Exception:
        return source

def _recheck_printed_summary(source, page_num, original, raw_root, pipeline, page_image=None, batch_crops=False):
    # First-pass page layout frequently omits a printed summary directly below
    # the last transaction table. Re-read an enlarged SOURCE-PDF crop with the
    # installed PaddleOCR-VL model, not a guessed/arithmetically built summary.
    if (source.suffix.lower() != '.pdf' and page_image is None) or _summary_visible(original):
        return original, False
    try:
        close_src = lambda: None
        if page_image is not None:
            from PIL import Image
            if isinstance(page_image, (str, Path)):
                rect_im = Image.open(str(page_image))
                page = True
                def save_region(top, bottom, path):
                    rw, rh = rect_im.size
                    y0 = max(0, min(rh - 1, int(round(rh * top))))
                    y1 = max(y0 + 1, min(rh, int(round(rh * bottom))))
                    rect_im.crop((0, y0, rw, y1)).save(str(path))
                def close_src():
                    rect_im.close()
            elif hasattr(page_image, 'shape'):
                page = True
                def save_region(top, bottom, path):
                    rh, rw = page_image.shape[:2]
                    y0 = max(0, min(rh - 1, int(round(rh * top))))
                    y1 = max(y0 + 1, min(rh, int(round(rh * bottom))))
                    crop = page_image[y0:y1, :]
                    if crop.ndim == 3 and crop.shape[2] >= 3:
                        crop_rgb = crop[:, :, :3][:, :, ::-1]
                    else:
                        crop_rgb = crop
                    Image.fromarray(crop_rgb).save(str(path))
            else:
                page = None
        if page_image is None or page is None:
            try:
                import fitz
            except ImportError:
                try:
                    import pymupdf as fitz
                except ImportError:
                    fitz = None
            if fitz is not None:
                pdf = fitz.open(str(source))
                page_count = pdf.page_count
                page = pdf[page_num - 1] if 0 < page_num <= page_count else None
                def save_region(top, bottom, path):
                    shape = page.rect
                    clip = fitz.Rect(shape.x0, shape.y0 + shape.height * top,
                                     shape.x1, shape.y0 + shape.height * bottom)
                    page.get_pixmap(matrix=fitz.Matrix(2.4, 2.4), clip=clip,
                                    alpha=False).save(str(path))
                close_src = pdf.close
            else:
                # PaddleOCR deployments frequently bundle PDFium instead of
                # PyMuPDF. Use that existing local renderer, never a cloud API.
                import pypdfium2 as pdfium
                pdf = pdfium.PdfDocument(str(source))
                page_count = len(pdf)
                page = pdf[page_num - 1] if 0 < page_num <= page_count else None
                def save_region(top, bottom, path):
                    width, height = page.get_size()
                    bitmap = page.render(scale=2.4, crop=(
                        0, height * (1.0 - bottom), 0, height * top))
                    bitmap.to_pil().save(str(path))
                close_src = pdf.close
        try:
            if page is None:
                return original, False
            detector = original.get('layout_det_res', {})
            layout_h = max(1, int(original.get('height', 0) or 0))
            bottoms = [
                box.get('coordinate', [0, 0, 0, 0])[3] / layout_h
                for box in detector.get('boxes', [])
                if isinstance(box, dict) and box.get('label') == 'table'
                and len(box.get('coordinate', [])) == 4
            ]
            if bottoms:
                start = max(.12, min(.70, max(bottoms) - .13))
                regions = [(start, min(.95, start + .38)), (.42, .85)]
                tb = max(bottoms)
                tight_top = max(0.0, min(0.88, tb - 0.015))
                tight_bot = min(0.98, max(tight_top + 0.12, tb + 0.12))
            else:
                regions = [(.42, .85), (.65, .98)]
                tight_top, tight_bot = 0.55, 0.95
            def _crop_has_ink(crop_path, min_ratio=0.003):
                try:
                    from PIL import Image
                    import numpy as np
                    with Image.open(str(crop_path)) as cim:
                        arr = np.asarray(cim.convert('L'))
                    return arr.size > 0 and float((arr < 210).mean()) >= min_ratio
                except Exception:
                    return True

            ink_crops = []
            for attempt, (top, bottom) in enumerate(regions[:2], 1):
                crop_file = raw_root / f'summary_source_{page_num:03d}_{attempt:02d}.png'
                save_region(top, bottom, crop_file)
                if _crop_has_ink(crop_file):
                    ink_crops.append(crop_file)

            if batch_crops and len(ink_crops) >= 2:
                try:
                    outputs = pipeline.predict_iter(
                        input=[str(p) for p in ink_crops],
                        use_doc_orientation_classify=True,
                        use_doc_unwarping=False,
                        use_layout_detection=True)
                    for output in outputs:
                        parsed = result_json(output)
                        if parsed and _summary_visible(parsed):
                            candidate = parsed.get('parsing_res_list', [])
                            original.setdefault('parsing_res_list', []).extend(candidate)
                            # The verifier independently parses the source fields
                            # and requires every control to reconcile exactly.
                            return original, True
                except Exception:
                    batch_crops = False

            if not (batch_crops and len(ink_crops) >= 2):
                for crop_file in ink_crops:
                    for output in pipeline.predict_iter(
                        input=str(crop_file),
                        use_doc_orientation_classify=True,
                        use_doc_unwarping=False,
                        use_layout_detection=True):
                        parsed = result_json(output)
                        if parsed and _summary_visible(parsed):
                            candidate = parsed.get('parsing_res_list', [])
                            original.setdefault('parsing_res_list', []).extend(candidate)
                            # The verifier independently parses the source fields
                            # and requires every control to reconcile exactly.
                            return original, True
            # Fallback when PP-DocLayoutV3 drops unboxed borderless footer summaries:
            # run direct VLM on a tight below-table crop with layout detection off.
            tight_crop = raw_root / f'summary_source_{page_num:03d}_03.png'
            save_region(tight_top, tight_bot, tight_crop)
            if not _crop_has_ink(tight_crop):
                return original, False
            for prompt in ('table', 'ocr'):
                try:
                    outputs = pipeline.predict_iter(
                        input=str(tight_crop),
                        use_doc_orientation_classify=False,
                        use_doc_unwarping=False,
                        use_layout_detection=False,
                        prompt_label=prompt)
                except TypeError:
                    outputs = pipeline.predict_iter(
                        input=str(tight_crop),
                        use_doc_orientation_classify=False,
                        use_doc_unwarping=False,
                        use_layout_detection=False)
                for output in outputs:
                    parsed = result_json(output)
                    if parsed and _summary_visible(parsed):
                        candidate = parsed.get('parsing_res_list', [])
                        original.setdefault('parsing_res_list', []).extend(candidate)
                        return original, True
        finally:
            close_src()
    except Exception as exc:
        status('SUMMARY_RECOVERY_SKIPPED',
               f'Source summary re-recognition unavailable: {type(exc).__name__}: {exc}')
    return original, False

def _analyze_table_alignment(html):
    import html as html_mod
    import re
    if not html or '<tr' not in html.lower():
        return None
    row_htmls = re.findall(r'<tr\b[^>]*>(.*?)</tr>', html, flags=re.S | re.I)
    rows = []
    for rhtml in row_htmls:
        cells = []
        for attrs, body in re.findall(r'<(?:td|th)\b([^>]*)>(.*?)</(?:td|th)>', rhtml, flags=re.S | re.I):
            txt = re.sub(r'<br\s*/?>', ' ', body, flags=re.I)
            txt = re.sub(r'<[^>]+>', ' ', txt)
            txt = html_mod.unescape(txt)
            txt = re.sub(r'\s+', ' ', txt).strip()
            cs_m = re.search(r'\bcolspan\s*=\s*["\']?(\d+)', attrs, flags=re.I)
            colspan = max(1, int(cs_m.group(1))) if cs_m else 1
            cells.append(txt)
            for _ in range(colspan - 1):
                cells.append('')
        if cells:
            rows.append(cells)
    if len(rows) < 3:
        return None

    date_hdr_re = re.compile(r'\b(?:POST\.?\s*DT|POSTING\s+DATE|TXN\.?\s*DT|TRAN\.?\s*DT|TRANS(?:ACTION)?\s+DATE|DATE)\b')
    val_hdr_re = re.compile(r'\b(?:VAL\.?\s*DT|VALUE\s+DATE)\b')
    bal_hdr_re = re.compile(r'\b(?:CLOSING\s+BAL(?:ANCE)?|BALANCE|BAL\.?)\b')
    amt_hdr_re = re.compile(r'\b(?:DEBIT|DR|WITHDRAWAL|CREDIT|CR|DEPOSIT|AMOUNT)\b')

    header_idx = None
    date_col = None
    bal_col = None
    dr_col = None
    cr_col = None
    amt_cols = []
    for idx in range(min(5, len(rows))):
        up = [c.upper() for c in rows[idx]]
        d_col = next((i for i, h in enumerate(up) if date_hdr_re.search(h) and not val_hdr_re.search(h)), None)
        b_col = next((i for i, h in enumerate(up) if bal_hdr_re.search(h)), None)
        a_cols = [i for i, h in enumerate(up) if amt_hdr_re.search(h) and not bal_hdr_re.search(h)]
        if d_col is not None and b_col is not None and a_cols:
            header_idx = idx
            date_col = d_col
            bal_col = b_col
            amt_cols = a_cols
            dr_col = next((i for i in a_cols if any(k in up[i] for k in ('DEBIT', 'WITHDRAWAL', 'DR'))), None)
            cr_col = next((i for i in a_cols if any(k in up[i] for k in ('CREDIT', 'DEPOSIT', 'CR'))), None)
            break
    if header_idx is None:
        return None

    date_re = re.compile(r'\b(?:\d{1,2}[-/.]\d{1,2}[-/.]\d{2,4}|\d{1,2}[-/ ][A-Za-z]{3}[-/ ]\d{2,4})\b')
    money_re = re.compile(r'(-?(?:\d{1,3}(?:,\d{2,3})+|\d+)\.\d{2})\s*(CR|DR)?\b', flags=re.I)

    def parse_money(cell):
        if not cell:
            return None
        m = money_re.search(cell)
        if not m:
            return None
        val = float(m.group(1).replace(',', ''))
        suf = (m.group(2) or '').upper()
        if suf == 'DR':
            val = -abs(val)
        elif suf == 'CR':
            val = abs(val)
        return val

    financial_rows = 0
    total_money_rows = 0
    dated_without_amount = 0
    amount_without_date = 0
    bf_merged_with_date = 0
    multi_date_in_cell = 0
    balance_breaks = 0
    prev_bal = None

    for row in rows[header_idx + 1:]:
        joined_up = ' '.join(row).upper()
        if 'STATEMENT SUMMARY' in joined_up or (
            re.search(r'\b(?:OPENING|OPE|OP\.?)\s+BAL', joined_up) and
            re.search(r'\b(?:CLOSING|CLO|CL\.?)\s+BAL', joined_up)
        ):
            break

        d_cell = row[date_col] if date_col < len(row) else ''
        dates = date_re.findall(d_cell)
        has_date = len(dates) > 0
        if len(dates) >= 2:
            multi_date_in_cell += 1

        dr_val = abs(parse_money(row[dr_col])) if (dr_col is not None and dr_col < len(row) and parse_money(row[dr_col]) is not None) else 0.0
        cr_val = abs(parse_money(row[cr_col])) if (cr_col is not None and cr_col < len(row) and parse_money(row[cr_col]) is not None) else 0.0
        has_move = any((c < len(row) and parse_money(row[c]) is not None) for c in amt_cols)
        bal_val = parse_money(row[bal_col]) if bal_col < len(row) else None
        has_bal = bal_val is not None
        has_money = has_move or has_bal
        if has_money:
            total_money_rows += 1

        is_bf_or_total = any(k in joined_up for k in (
            'BROUGHT', 'FORWARD', 'B/F', 'OPENING BAL', 'CLOSING BAL', 'CARRIED', 'C/F', 'TOTAL'
        ))
        if is_bf_or_total:
            if has_date and has_money:
                bf_merged_with_date += 1
            elif has_bal and prev_bal is None:
                prev_bal = bal_val
            continue

        if has_date and not has_money:
            dated_without_amount += 1
            continue

        if has_money:
            financial_rows += 1
            if not has_date:
                amount_without_date += 1
            if prev_bal is not None and bal_val is not None and (dr_col is not None or cr_col is not None):
                expected = round(prev_bal - dr_val + cr_val, 2)
                if abs(expected - bal_val) > 0.02:
                    balance_breaks += 1
            if bal_val is not None:
                prev_bal = bal_val

    defect_score = (
        dated_without_amount * 2 +
        amount_without_date * 2 +
        bf_merged_with_date * 3 +
        multi_date_in_cell * 3 +
        balance_breaks * 2
    )
    needs_recheck = (
        (dated_without_amount + amount_without_date + bf_merged_with_date + multi_date_in_cell) >= 2
        or (bf_merged_with_date >= 1 and balance_breaks >= 1)
        or (balance_breaks >= 2 and (dated_without_amount + amount_without_date + bf_merged_with_date) >= 1)
    )
    return {
        'financial_rows': financial_rows,
        'total_money_rows': total_money_rows,
        'dated_without_amount': dated_without_amount,
        'amount_without_date': amount_without_date,
        'bf_merged_with_date': bf_merged_with_date,
        'multi_date_in_cell': multi_date_in_cell,
        'balance_breaks': balance_breaks,
        'defect_score': defect_score,
        'needs_recheck': needs_recheck,
    }

def _build_row_guided_table_crop(preproc_img, bbox, out_path):
    try:
        import math
        import cv2
        import numpy as np
        if preproc_img is None or not hasattr(preproc_img, 'shape') or len(bbox) != 4:
            return None
        H, W = preproc_img.shape[:2]
        pad = 12
        x0 = max(0, int(round(bbox[0])) - pad)
        y0 = max(0, int(round(bbox[1])) - pad)
        x1 = min(W, int(round(bbox[2])) + pad)
        y1 = min(H, int(round(bbox[3])) + pad)
        if x1 - x0 < 200 or y1 - y0 < 120:
            return None
        crop = preproc_img[y0:y1, x0:x1].copy()

        gray = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY) if crop.ndim == 3 else crop.copy()
        ch, cw = gray.shape
        bw = cv2.adaptiveThreshold(gray, 255, cv2.ADAPTIVE_THRESH_GAUSSIAN_C, cv2.THRESH_BINARY_INV, 31, 15)
        contours, _ = cv2.findContours(bw, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        big = sorted(
            [c for c in contours if cv2.boundingRect(c)[2] > cw * 0.70 and cv2.boundingRect(c)[3] > ch * 0.60],
            key=cv2.contourArea, reverse=True)
        if big:
            c = big[0]
            _, _, bww, bwh = cv2.boundingRect(c)
            if cv2.contourArea(c) / float(max(1, bww * bwh)) >= 0.78:
                pts = c.reshape(-1, 2).astype(np.float32)
                s = pts.sum(axis=1)
                d = pts[:, 0] - pts[:, 1]
                tl, br, tr, bl = pts[np.argmin(s)], pts[np.argmax(s)], pts[np.argmax(d)], pts[np.argmin(d)]
                top_ang = abs(math.degrees(math.atan2(float(tr[1] - tl[1]), float(tr[0] - tl[0]))))
                bot_ang = abs(math.degrees(math.atan2(float(br[1] - bl[1]), float(br[0] - bl[0]))))
                drift = max(abs(float(tr[1] - tl[1])), abs(float(br[1] - bl[1])), abs(float(bl[0] - tl[0])), abs(float(br[0] - tr[0])))
                if drift >= 6.0 and top_ang <= 10.0 and bot_ang <= 10.0:
                    tw_f = max(float(np.linalg.norm(tr - tl)), float(np.linalg.norm(br - bl)))
                    th_f = max(float(np.linalg.norm(bl - tl)), float(np.linalg.norm(br - tr)))
                    m = 6.0
                    src_q = np.array([tl, tr, br, bl], dtype=np.float32)
                    dst_q = np.array([[m, m], [m + tw_f, m], [m + tw_f, m + th_f], [m, m + th_f]], dtype=np.float32)
                    Hmat = cv2.getPerspectiveTransform(src_q, dst_q)
                    crop = cv2.warpPerspective(
                        crop, Hmat, (int(round(tw_f + 2 * m)), int(round(th_f + 2 * m))),
                        flags=cv2.INTER_CUBIC, borderValue=(255, 255, 255))

        th, tw = crop.shape[:2]
        gray = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY) if crop.ndim == 3 else crop.copy()
        tbw = cv2.adaptiveThreshold(gray, 255, cv2.ADAPTIVE_THRESH_GAUSSIAN_C, cv2.THRESH_BINARY_INV, 31, 15)

        vlines = cv2.HoughLinesP(tbw, 1, np.pi / 1800, threshold=max(40, int(th * 0.22)), minLineLength=max(40, int(th * 0.35)), maxLineGap=25)
        v_mask = np.zeros_like(tbw)
        v_xs = []
        if vlines is not None:
            for lx1, ly1, lx2, ly2 in vlines[:, 0]:
                if abs(lx2 - lx1) < 28 and abs(ly2 - ly1) > th * 0.35:
                    cv2.line(v_mask, (lx1, ly1), (lx2, ly2), 255, 13)
                    v_xs.append((lx1 + lx2) / 2.0)
        v_xs.sort()
        v_clusters = []
        for x in v_xs:
            if not v_clusters or x - v_clusters[-1][-1] > 20:
                v_clusters.append([x])
            else:
                v_clusters[-1].append(x)
        v_cols = [int(np.mean(g)) for g in v_clusters]

        h_proj = (cv2.dilate(tbw, np.ones((3, 1), np.uint8)) > 0).sum(axis=1)
        h_ys = [y for y in range(th) if h_proj[y] > tw * 0.55]
        h_clusters = []
        for y in h_ys:
            if not h_clusters or y - h_clusters[-1][-1] > 8:
                h_clusters.append([y])
            else:
                h_clusters[-1].append(y)
        h_rules = [int(np.mean(g)) for g in h_clusters]
        h_mask = np.zeros_like(tbw)
        for hy in h_rules:
            cv2.line(h_mask, (0, hy), (tw - 1, hy), 255, 9)

        header_rules = [y for y in h_rules if 15 < y < int(th * 0.18)]
        body_y0 = (header_rules[-1] + 5) if header_rules else int(th * 0.065)
        footer_rules = [y for y in h_rules if y > int(th * 0.85)]
        body_y1 = (footer_rules[0] - 4) if footer_rules else th - 5
        if body_y1 <= body_y0 + 30:
            return None

        internal_h = [y for y in h_rules if body_y0 + 15 < y < body_y1 - 15]
        if len(internal_h) >= 5:
            return None

        clean = cv2.subtract(tbw, cv2.bitwise_or(v_mask, h_mask))
        outer_left = max([0] + [x for x in v_cols if x <= 25])
        outer_right = min([tw - 1] + [x for x in v_cols if x >= tw - 25])
        inner_v = [x for x in v_cols if 25 < x < tw - 25]
        left_x0 = outer_left + 6
        left_x1 = (inner_v[0] - 6) if inner_v and inner_v[0] >= 45 else int(tw * 0.10)
        right_x0 = (inner_v[-1] + 6) if inner_v and (outer_right - inner_v[-1]) >= 55 else int(tw * 0.85)
        right_x1 = outer_right - 6
        if left_x1 <= left_x0 + 10 or right_x1 <= right_x0 + 10:
            return None

        def find_bands(xa, xb):
            sub = clean[body_y0:body_y1, xa:xb]
            proj = (sub > 0).sum(axis=1)
            min_h = max(6, int(th * 0.006))
            bands = []
            in_b = False
            start_i = 0
            for i, val in enumerate(proj):
                if val >= 4 and not in_b:
                    start_i = i
                    in_b = True
                elif val < 4 and in_b:
                    if i - start_i >= min_h:
                        bands.append((body_y0 + start_i, body_y0 + i - 1))
                    in_b = False
            if in_b and len(proj) - start_i >= min_h:
                bands.append((body_y0 + start_i, body_y0 + len(proj) - 1))
            return bands

        lb = find_bands(left_x0, left_x1)
        rb = find_bands(right_x0, right_x1)
        if len(rb) < 3 or len(lb) < 2:
            return None

        line_h = float(np.median([b[1] - b[0] + 1 for b in (lb + rb)])) if (lb + rb) else 15.0
        tol = max(14.0, line_h * 1.1)
        rows = []
        used_l = set()
        for ry0, ry1 in rb:
            rc = (ry0 + ry1) / 2.0
            best_li = None
            best_d = tol
            for li, (ly0, ly1) in enumerate(lb):
                if li in used_l:
                    continue
                d = abs((ly0 + ly1) / 2.0 - rc)
                if d < best_d:
                    best_d = d
                    best_li = li
            if best_li is not None:
                used_l.add(best_li)
                rows.append((lb[best_li], (ry0, ry1)))
            else:
                rows.append((None, (ry0, ry1)))
        for li, band in enumerate(lb):
            if li not in used_l:
                rows.append((band, None))
        rows.sort(key=lambda item: (item[1][0] if item[1] is not None else item[0][0]))

        clean_pad = cv2.dilate(clean, np.ones((3, 1), np.uint8))
        mid_x = (outer_left + outer_right) // 2

        def poly_ink(yl, ym, yr):
            n_pts = max(12, tw // 8)
            xs1 = np.linspace(outer_left + 4, mid_x, n_pts).astype(int)
            ys1 = np.clip(np.round(np.linspace(yl, ym, len(xs1))).astype(int), 0, th - 1)
            xs2 = np.linspace(mid_x, outer_right - 4, n_pts).astype(int)
            ys2 = np.clip(np.round(np.linspace(ym, yr, len(xs2))).astype(int), 0, th - 1)
            hits_exact = float((clean[ys1, xs1] > 0).mean() + (clean[ys2, xs2] > 0).mean()) * 0.5
            hits_pad = float((clean_pad[ys1, xs1] > 0).mean() + (clean_pad[ys2, xs2] > 0).mean()) * 0.5
            return hits_exact, hits_pad

        drawn = 0
        for i in range(1, len(rows)):
            pl, pr = rows[i - 1]
            cl, cr = rows[i]
            yr = (cr[0] - 4) if cr is not None else (cl[0] - 4)
            if cr is not None and pr is not None and (cr[0] - pr[1]) <= line_h:
                yr = (pr[1] + cr[0]) // 2
            yl = (cl[0] - 4) if cl is not None else yr
            if cl is not None and pl is not None and (cl[0] - pl[1]) <= line_h:
                yl = (pl[1] + cl[0]) // 2
            ym0 = (yl + yr) // 2
            best = (9.0, 9.0, 99, yl, ym0, yr)
            for dl in (-2, -1, 0, 1, 2):
                for dr in (-2, -1, 0, 1, 2):
                    yl2 = max(body_y0, min(body_y1, yl + dl))
                    yr2 = max(body_y0, min(body_y1, yr + dr))
                    for dm in (-4, -2, -1, 0, 1, 2, 4):
                        ym2 = max(body_y0, min(body_y1, (yl2 + yr2) // 2 + dm))
                        he, hp = poly_ink(yl2, ym2, yr2)
                        cand = (he, hp, abs(dl) + abs(dr) + abs(dm), yl2, ym2, yr2)
                        if cand < best:
                            best = cand
            if best[0] < 0.025:
                drawn += 1
                cv2.line(crop, (outer_left + 2, best[3]), (mid_x, best[4]), (60, 60, 60), 1)
                cv2.line(crop, (mid_x, best[4]), (outer_right - 2, best[5]), (60, 60, 60), 1)

        if drawn < 3:
            return None
        from PIL import Image
        crop_rgb = crop[:, :, :3][:, :, ::-1] if crop.ndim == 3 and crop.shape[2] >= 3 else crop
        Image.fromarray(crop_rgb).save(str(out_path))
        return out_path
    except Exception:
        return None

def _recheck_misaligned_borderless_tables(data, preproc_img, raw_root, source_index, page_index, pipeline):
    if not isinstance(data, dict) or preproc_img is None:
        return
    blocks = data.get('parsing_res_list', [])
    if not isinstance(blocks, list):
        return
    for block_idx, block in enumerate(blocks):
        if not isinstance(block, dict) or block.get('block_label') != 'table':
            continue
        bbox = block.get('block_bbox')
        if not isinstance(bbox, (list, tuple)) or len(bbox) != 4:
            continue
        orig_html = str(block.get('block_content', ''))
        orig_stats = _analyze_table_alignment(orig_html)
        if not orig_stats or not orig_stats.get('needs_recheck'):
            continue
        guided_path = raw_root / f'table_guided_s{source_index:03d}_p{page_index:03d}_b{block_idx:02d}.png'
        built = _build_row_guided_table_crop(preproc_img, bbox, guided_path)
        if built is None:
            continue
        try:
            outputs = pipeline.predict_iter(
                input=str(built),
                use_doc_orientation_classify=False,
                use_doc_unwarping=False,
                use_layout_detection=False,
                prompt_label='table')
        except TypeError:
            outputs = pipeline.predict_iter(
                input=str(built),
                use_doc_orientation_classify=False,
                use_doc_unwarping=False,
                use_layout_detection=False)
        cand_html = None
        for out in outputs:
            parsed = result_json(out)
            if not parsed:
                continue
            cand_blocks = parsed.get('parsing_res_list', [])
            cand_texts = [
                str(b.get('block_content', ''))
                for b in cand_blocks
                if isinstance(b, dict) and '<tr' in str(b.get('block_content', '')).lower()
            ]
            if cand_texts:
                cand_html = cand_texts[0]
                break
        if not cand_html:
            status('TABLE_ROW_GUIDED_KEPT_ORIGINAL',
                   f'Kept original table on page {page_index} (no candidate HTML extracted).')
            continue
        cand_stats = _analyze_table_alignment(cand_html)
        min_rows = max(3, int(orig_stats['total_money_rows'] * 0.85))
        if (cand_stats is not None and
                cand_stats['total_money_rows'] >= min_rows and
                cand_stats['defect_score'] < orig_stats['defect_score'] and
                cand_stats['balance_breaks'] <= orig_stats['balance_breaks']):
            block['block_content'] = cand_html
            status('TABLE_ROW_GUIDED_RECOVERY',
                   f'Replaced drifted borderless table on page {page_index} '
                   f'(defect_score {orig_stats["defect_score"]} -> {cand_stats["defect_score"]}).')
        else:
            status('TABLE_ROW_GUIDED_KEPT_ORIGINAL',
                   f'Kept original table on page {page_index} '
                   f'(orig defect_score={orig_stats["defect_score"]}, '
                   f'cand={(cand_stats or {}).get("defect_score")}).')

def _get_available_ram_mb():
    if os.name != 'nt':
        return 0
    try:
        import ctypes
        class _MemStatusEx(ctypes.Structure):
            _fields_ = [
                ('dwLength', ctypes.c_uint32),
                ('dwMemoryLoad', ctypes.c_uint32),
                ('ullTotalPhys', ctypes.c_uint64),
                ('ullAvailPhys', ctypes.c_uint64),
                ('ullTotalPageFile', ctypes.c_uint64),
                ('ullAvailPageFile', ctypes.c_uint64),
                ('ullTotalVirtual', ctypes.c_uint64),
                ('ullAvailVirtual', ctypes.c_uint64),
                ('ullAvailExtendedVirtual', ctypes.c_uint64),
            ]
        st = _MemStatusEx()
        st.dwLength = ctypes.sizeof(st)
        if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(st)):
            return int(st.ullAvailPhys // (1024 * 1024))
    except Exception:
        pass
    return 0

def _compute_ram_wave_capacity(total_items, per_photo_mb=48, reserve_mb=2560, avail_mb=None):
    if total_items <= 0:
        return 0
    avail = _get_available_ram_mb() if avail_mb is None else int(avail_mb)
    if avail <= 0:
        return total_items
    per_photo = max(8, int(per_photo_mb))
    usable = max(per_photo * 4, avail - max(0, int(reserve_mb)))
    return min(total_items, max(4, int(usable // per_photo)))

def _plan_wave_groups(wave, gpu_parallel_slots=1):
    wave_unwarp = [it for it in wave if it.get('use_unwarp')]
    wave_flat = [it for it in wave if not it.get('use_unwarp')]
    if not wave_unwarp and not wave_flat:
        return []
    if not wave_flat:
        return [('run', wave_unwarp, True)]
    if not wave_unwarp:
        return [('run', wave_flat, False)]
    min_full = max(2, int(gpu_parallel_slots or 1))
    # Avoid draining the multi-slot GPU pipeline for a tiny tail group (e.g. 5 curved + 1 flat):
    # - Majority curved + tiny flat tail -> absorb flat tail into ONE overlapped use_doc_unwarping=True pass
    #   (CPU UVDoc overlaps with remote GPU VLM at ~0 extra wall-clock cost).
    # - Minority curved + larger flat group -> pre-unwarp just the 1-2 curved items via UVDoc, then
    #   run ALL photos in ONE overlapped use_doc_unwarping=False pass.
    if len(wave_flat) < min_full and len(wave_unwarp) >= len(wave_flat):
        return [('run', list(wave), True)]
    if len(wave_unwarp) < min_full:
        return [('pre_unwarp_merge', list(wave), False)]
    return [('run', wave_unwarp, True), ('run', wave_flat, False)]

def _pre_unwarp_items(items, pipeline, prep_dir):
    try:
        import cv2
        pre_pp = getattr(getattr(pipeline, 'paddlex_pipeline', None), 'doc_preprocessor_pipeline', None)
        if pre_pp is None:
            return False
        targets = [it for it in items if it.get('use_unwarp')]
        if not targets:
            return True
        prep_dir.mkdir(parents=True, exist_ok=True)
        in_paths = [str(it['effective_input']) for it in targets]
        results = list(pre_pp.predict(
            in_paths,
            use_doc_orientation_classify=True,
            use_doc_unwarping=True,
        ))
        if len(results) != len(targets):
            return False
        for it, res in zip(targets, results):
            out_img = res.get('output_img') if isinstance(res, dict) else None
            if out_img is None:
                return False
            out_path = prep_dir / f'unwarped_{int(it.get("source_index", 0)):04d}.png'
            if not cv2.imwrite(str(out_path), out_img):
                return False
            it['effective_input'] = out_path
            it['use_unwarp'] = False
        return True
    except Exception:
        return False

try:
    sources = json.loads(manifest_path.read_text(encoding='utf-8-sig'))
    if not isinstance(sources, list) or not sources:
        raise RuntimeError('Recognition manifest contains no source files.')

    status('LOAD_PADDLE', f'Loading PaddleOCR-VL 1.6 production recognition for {len(sources)} source file(s).')
    from paddleocr import PaddleOCRVL

    enable_mkldnn = os.environ.get('AAH_BANK_OCR_MKLDNN', '0').strip() == '1'
    skip_pdf_unwarp = os.environ.get('AAH_BANK_OCR_SKIP_PDF_UNWARP', '1').strip() == '1'
    skip_flat_image_unwarp = os.environ.get('AAH_BANK_OCR_SKIP_FLAT_IMAGE_UNWARP', '1').strip() == '1'
    use_remote_gpu = os.environ.get('AAH_BANK_OCR_USE_REMOTE_GPU', '0').strip() == '1'
    use_queues_enabled = use_remote_gpu and os.environ.get('AAH_BANK_OCR_USE_QUEUES', '1').strip() == '1'
    max_image_edge = int(os.environ.get('AAH_BANK_OCR_MAX_IMAGE_EDGE', '2400').strip() or '2400')
    remote_api_key = os.environ.get('AAH_BANK_OCR_API_KEY', '').strip()
    gpu_parallel_slots = max(1, int(os.environ.get('AAH_BANK_OCR_GPU_PARALLEL_SLOTS', '1').strip() or '1'))
    vl_max_concurrency = max(1, int(os.environ.get('AAH_BANK_OCR_VL_MAX_CONCURRENCY', '1').strip() or '1'))
    ram_reserve_mb = max(512, int(os.environ.get('AAH_BANK_OCR_RAM_RESERVE_MB', '2560').strip() or '2560'))
    per_photo_budget_mb = max(16, int(os.environ.get('AAH_BANK_OCR_PER_PHOTO_BUDGET_MB', '48').strip() or '48'))

    vl_kwargs = dict(
        pipeline_version='v1.6',
        device='cpu',
        use_doc_orientation_classify=True,
        use_doc_unwarping=True,
        use_layout_detection=True,
        format_block_content=True,
        use_queues=use_queues_enabled,
        enable_mkldnn=enable_mkldnn,
        cpu_threads=max(1, cpu_threads),
        vl_rec_backend='llama-cpp-server',
        vl_rec_server_url=server_url,
        vl_rec_max_concurrency=vl_max_concurrency,
    )
    if remote_api_key:
        vl_kwargs['vl_rec_api_key'] = remote_api_key
    try:
        pipeline = PaddleOCRVL(**vl_kwargs)
    except TypeError:
        vl_kwargs.pop('vl_rec_api_key', None)
        try:
            pipeline = PaddleOCRVL(**vl_kwargs)
        except TypeError:
            vl_kwargs.pop('vl_rec_max_concurrency', None)
            pipeline = PaddleOCRVL(**vl_kwargs)

    RASTER_EXTS = {'.jpg', '.jpeg', '.png', '.bmp', '.tif', '.tiff', '.webp'}
    records = []
    source_errors = []
    total = len(sources)
    raster_source_count = sum(1 for s in sources if Path(s).suffix.lower() in RASTER_EXTS)
    is_multi_image_batch = total > 1 and raster_source_count >= 2
    batch_summary_found = False
    deferred_summary_candidates = []
    prep_dir = raw_root / '_prepped'
    summary_cand_dir = raw_root / '_summary_candidates'

    def _extract_preproc_img(res_obj):
        try:
            dp = res_obj['doc_preprocessor_res'] if hasattr(res_obj, '__getitem__') else None
            if isinstance(dp, dict):
                out_arr = dp.get('output_img')
                if out_arr is not None and hasattr(out_arr, 'shape'):
                    return out_arr.copy()
        except Exception:
            pass
        return None

    def _save_candidate_png(preproc_arr, src_idx):
        if preproc_arr is None or not hasattr(preproc_arr, 'shape'):
            return None
        try:
            from PIL import Image
            summary_cand_dir.mkdir(parents=True, exist_ok=True)
            out_p = summary_cand_dir / f'cand_{src_idx:03d}.png'
            arr_rgb = preproc_arr[:, :, :3][:, :, ::-1] if preproc_arr.ndim == 3 and preproc_arr.shape[2] >= 3 else preproc_arr
            Image.fromarray(arr_rgb).save(str(out_p))
            return out_p
        except Exception:
            return None

    def _handle_page_result(source, source_index, page_index, res):
        page_dir = raw_root / f'{source_index:03d}'
        page_dir.mkdir(parents=True, exist_ok=True)
        json_path = page_dir / f'page_{page_index:03d}.json'
        preproc_img = _extract_preproc_img(res)
        data = result_json(res)
        if data is not None:
            _recheck_misaligned_borderless_tables(
                data, preproc_img, raw_root, source_index, page_index, pipeline)
            json_path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding='utf-8')
        else:
            saver = getattr(res, 'save_to_json', None)
            if not callable(saver):
                raise RuntimeError('PaddleOCR result does not expose JSON output.')
            saver(save_path=str(json_path))
            if not json_path.exists():
                raise RuntimeError('PaddleOCR did not save raw page JSON.')
        records.append({
            'id': f'S{source_index:03d}P{page_index:03d}',
            'source': str(source),
            'source_index': source_index,
            'source_page': page_index,
            'json_path': str(json_path),
        })
        status(
            'PAGE_OCR_COMPLETE',
            f'Recognized source {source_index} of {total}, page {page_index}.',
            source=str(source),
            source_index=source_index,
            source_total=total,
            source_page=page_index,
            raw_json=str(json_path),
        )
        return preproc_img, json_path

    def _finalize_source_summary(source, source_index, page_count, last_preproc_image, is_last_source):
        global batch_summary_found
        if not page_count or not (source.suffix.lower() == '.pdf' or last_preproc_image is not None):
            return
        last_record = records[-1]
        last_page_file = Path(last_record['json_path'])
        last_page = json.loads(last_page_file.read_text(encoding='utf-8'))
        original_page = last_page['res'] if isinstance(last_page.get('res'), dict) else last_page
        if _summary_visible(original_page):
            batch_summary_found = True
            return
        is_raster_single = is_multi_image_batch and source.suffix.lower() in RASTER_EXTS and page_count == 1
        if is_raster_single:
            clue = _has_summary_clue(original_page)
            if clue or is_last_source:
                cand_png = _save_candidate_png(last_preproc_image, source_index)
                deferred_summary_candidates.append({
                    'source': source,
                    'source_index': source_index,
                    'page_count': page_count,
                    'page_file': last_page_file,
                    'cand_png': cand_png,
                    'has_clue': clue,
                    'is_last': is_last_source,
                })
            return
        status('SUMMARY_REGION_RECHECK',
               'Printed summary not in OCR output; checking the original last-page region.',
               source=str(source), page=page_count)
        _, recovered = _recheck_printed_summary(
            source, page_count, original_page, raw_root, pipeline,
            page_image=last_preproc_image, batch_crops=use_queues_enabled)
        if recovered:
            batch_summary_found = True
            last_page_file.write_text(
                json.dumps(last_page, ensure_ascii=False, indent=2),
                encoding='utf-8')
            status('SUMMARY_REGION_RECOVERED',
                   'Additional source-backed summary blocks saved for verifier.',
                   source=str(source), page=page_count)
        else:
            status('SUMMARY_REGION_UNREADABLE',
                   'Printed summary not recovered; normal AAH review gate remains active.',
                   source=str(source), page=page_count)

    # Precompute effective input path + smart unwarp decision per source concurrently
    import concurrent.futures
    prepared_items = []
    def _prep_source_entry(entry):
        source_index, source_text = entry
        source = Path(source_text)
        if not source.exists():
            return None, {'source': str(source), 'error': 'Source file no longer exists.'}
        is_pdf = source.suffix.lower() == '.pdf'
        is_raster = source.suffix.lower() in RASTER_EXTS
        effective_input = _prepare_source_image(source, prep_dir, max_image_edge) if is_raster else source
        if is_pdf:
            use_unwarp = _pdf_needs_neural_unwarp(source) if skip_pdf_unwarp else True
        elif is_raster and skip_flat_image_unwarp:
            use_unwarp = _needs_neural_unwarp(effective_input)
        else:
            use_unwarp = True
        return {
            'source': source,
            'source_index': source_index,
            'effective_input': effective_input,
            'is_raster': is_raster,
            'use_unwarp': use_unwarp,
        }, None

    prep_entries = list(enumerate(sources, 1))
    if len(prep_entries) > 1:
        with concurrent.futures.ThreadPoolExecutor(max_workers=min(8, max(2, cpu_threads), len(prep_entries))) as prep_pool:
            prep_outcomes = list(prep_pool.map(_prep_source_entry, prep_entries))
    else:
        prep_outcomes = [_prep_source_entry(e) for e in prep_entries]

    for item_res, err_res in prep_outcomes:
        if err_res is not None:
            source_errors.append(err_res)
        elif item_res is not None:
            prepared_items.append(item_res)

    def _run_single_item(item, is_last_source):
        source = item['source']
        source_index = item['source_index']
        status(
            'SOURCE_OCR',
            f'Recognizing source {source_index} of {total}: {source.name}',
            source=str(source),
            source_index=source_index,
            source_total=total,
        )
        try:
            page_count = 0
            last_preproc_image = None
            generator = pipeline.predict_iter(
                input=str(item['effective_input']),
                use_doc_orientation_classify=True,
                use_doc_unwarping=item['use_unwarp'],
                use_layout_detection=True,
            )
            for page_index, res in enumerate(generator, 1):
                page_count += 1
                preproc_img, _ = _handle_page_result(source, source_index, page_index, res)
                last_preproc_image = preproc_img
                try:
                    del res
                except Exception:
                    pass
                gc.collect()
            try:
                del generator
            except Exception:
                pass
            gc.collect()
            _finalize_source_summary(source, source_index, page_count, last_preproc_image, is_last_source)
            last_preproc_image = None
            gc.collect()
            if page_count == 0:
                source_errors.append({'source': str(source), 'error': 'PaddleOCR-VL returned no page result.'})
        except Exception as exc:
            source_errors.append({
                'source': str(source),
                'error': f'{type(exc).__name__}: {exc}',
                'traceback': traceback.format_exc(),
            })

    # When Remote GPU + queues are enabled, partition raster images by use_unwarp
    # (True vs False) so all same-unwarp photos run in ONE overlapped CPU+GPU pipeline
    # even when one middle photo has a different flatness classification.
    max_source_index = max((it['source_index'] for it in prepared_items), default=0)

    def _run_raster_group(group, force_unwarp=None):
        if len(group) == 1:
            it = group[0]
            _run_single_item(it, it['source_index'] == max_source_index)
            return
        group_unwarp = group[0]['use_unwarp'] if force_unwarp is None else bool(force_unwarp)
        status(
            'SOURCE_OCR',
            f'Recognizing {len(group)} image page(s) in overlapped GPU pipeline ({group[0]["source"].name} ... {group[-1]["source"].name})',
            source=str(group[0]['source']),
            source_index=group[0]['source_index'],
            source_total=total,
        )
        try:
            batch_inputs = [str(it['effective_input']) for it in group]
            gen = pipeline.predict_iter(
                input=batch_inputs,
                use_doc_orientation_classify=True,
                use_doc_unwarping=group_unwarp,
                use_layout_detection=True,
            )
            processed_in_group = 0
            for g_idx, res in enumerate(gen):
                if g_idx >= len(group):
                    break
                it = group[g_idx]
                preproc_img, _ = _handle_page_result(it['source'], it['source_index'], 1, res)
                _finalize_source_summary(it['source'], it['source_index'], 1, preproc_img, it['source_index'] == max_source_index)
                processed_in_group += 1
                try:
                    del preproc_img, res
                except Exception:
                    pass
                gc.collect()
            try:
                del gen
            except Exception:
                pass
            gc.collect()
            if processed_in_group < len(group):
                for rem in group[processed_in_group:]:
                    _run_single_item(rem, rem['source_index'] == max_source_index)
        except Exception:
            for it in group:
                if not any(r['source_index'] == it['source_index'] for r in records):
                    _run_single_item(it, it['source_index'] == max_source_index)

    if use_queues_enabled:
        raster_items = [it for it in prepared_items if it['is_raster']]
        non_raster = [it for it in prepared_items if not it['is_raster']]
        if raster_items:
            avail_mb = _get_available_ram_mb()
            wave_cap = _compute_ram_wave_capacity(
                len(raster_items),
                per_photo_mb=per_photo_budget_mb,
                reserve_mb=ram_reserve_mb,
                avail_mb=avail_mb,
            )
            waves = [raster_items[i:i + wave_cap] for i in range(0, len(raster_items), wave_cap)]
            for w_idx, wave in enumerate(waves, 1):
                status(
                    'OCR_WAVE',
                    f'OCR Extraction Stage wave {w_idx} of {len(waves)}: {len(wave)} photo(s) '
                    f'(GPU slots={gpu_parallel_slots}, VLM concurrency={vl_max_concurrency}, free RAM={avail_mb} MB)',
                    wave_index=w_idx,
                    wave_count=len(waves),
                    wave_photos=len(wave),
                )
                for action, grp, grp_unwarp in _plan_wave_groups(wave, gpu_parallel_slots):
                    if action == 'pre_unwarp_merge':
                        if _pre_unwarp_items(grp, pipeline, prep_dir):
                            _run_raster_group(grp, force_unwarp=False)
                        else:
                            w_unwarp = [it for it in grp if it['use_unwarp']]
                            w_flat = [it for it in grp if not it['use_unwarp']]
                            if w_unwarp:
                                _run_raster_group(w_unwarp, force_unwarp=True)
                            if w_flat:
                                _run_raster_group(w_flat, force_unwarp=False)
                    else:
                        _run_raster_group(grp, force_unwarp=grp_unwarp)
                gc.collect()
        for it in non_raster:
            _run_single_item(it, it['source_index'] == max_source_index)
    else:
        for it in prepared_items:
            _run_single_item(it, it['source_index'] == max_source_index)

    records.sort(key=lambda r: (int(r.get('source_index', 0)), int(r.get('source_page', 0))))

    # Deferred batch-level summary recheck: only runs for multi-image batches when
    # NO page already contained a visible summary, and only checks candidate end pages.
    if is_multi_image_batch and not batch_summary_found and deferred_summary_candidates:
        ordered_cands = sorted(
            deferred_summary_candidates,
            key=lambda c: (0 if c['has_clue'] else 1, 0 if c['is_last'] else 1, -c['source_index']),
        )[:2]
        for cand in ordered_cands:
            page_file = cand['page_file']
            last_page = json.loads(page_file.read_text(encoding='utf-8'))
            original_page = last_page['res'] if isinstance(last_page.get('res'), dict) else last_page
            status('SUMMARY_REGION_RECHECK',
                   f'Printed summary not in OCR output; checking candidate end page ({cand["source"].name}).',
                   source=str(cand['source']), page=cand['page_count'])
            _, recovered = _recheck_printed_summary(
                cand['source'], cand['page_count'], original_page, raw_root, pipeline,
                page_image=cand['cand_png'] or cand['source'], batch_crops=use_queues_enabled)
            if recovered:
                batch_summary_found = True
                page_file.write_text(
                    json.dumps(last_page, ensure_ascii=False, indent=2),
                    encoding='utf-8')
                status('SUMMARY_REGION_RECOVERED',
                       'Additional source-backed summary blocks saved for verifier.',
                       source=str(cand['source']), page=cand['page_count'])
                break
            status('SUMMARY_REGION_UNREADABLE',
                   'Printed summary not recovered; normal AAH review gate remains active.',
                   source=str(cand['source']), page=cand['page_count'])

    import shutil
    for tmp_dir in (prep_dir, summary_cand_dir):
        try:
            if tmp_dir.exists():
                shutil.rmtree(tmp_dir, ignore_errors=True)
        except Exception:
            pass

    try:
        del pipeline
    except Exception:
        pass
    gc.collect()

    final = {
        'stage': 'RECOGNITION_SUCCESS' if records else 'RECOGNITION_FAILED',
        'records': records,
        'source_errors': source_errors,
        'recognized_pages': len(records),
        'source_count': len(sources),
    }
    result_path.write_text(json.dumps(final, ensure_ascii=False, indent=2), encoding='utf-8')

    if not records:
        status('RECOGNITION_FAILED', 'PaddleOCR-VL returned no usable raw page JSON.', source_errors=len(source_errors))
        sys.exit(4)

    status(
        'RECOGNITION_SUCCESS',
        f'Raw recognition completed: {len(records)} page(s). AAH document verification is next.',
        recognized_pages=len(records),
        source_errors=len(source_errors),
        result=str(result_path),
    )
    sys.exit(0)

except Exception as exc:
    tb = traceback.format_exc()
    try:
        result_path.write_text(json.dumps({
            'stage': 'RECOGNITION_FAILED',
            'records': [],
            'source_errors': [{'source': '', 'error': f'{type(exc).__name__}: {exc}', 'traceback': tb}],
        }, ensure_ascii=False, indent=2), encoding='utf-8')
        status('RECOGNITION_FAILED', f'{type(exc).__name__}: {exc}')
    except Exception:
        pass
    print(tb, file=sys.stderr, flush=True)
    sys.exit(5)
""";

    internal static string NormalizeRemoteGpuV1Url(string rawUrl)
    {
        var trimmed = (rawUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0) return string.Empty;
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = "http://" + trimmed;
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        return trimmed + "/v1";
    }

    internal static string NormalizeRemoteGpuBaseUrl(string? rawUrl)
    {
        var trimmed = (rawUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0) return string.Empty;
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = "http://" + trimmed;
        foreach (var suffix in new[] { "/bank-ocr/v1", "/v1/bank-ocr", "/v1", "/health" })
        {
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^suffix.Length].TrimEnd('/');
                break;
            }
        }
        return trimmed;
    }

    internal static (bool Enabled, string BaseUrl, string ApiKey, string ConfigPath) TryReadInvoiceVisionRemoteGpuConfig(
        string? overrideConfigPath = null)
    {
        var targetPath = string.IsNullOrWhiteSpace(overrideConfigPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InvoiceVisionChild",
                "remote_gpu.json")
            : Path.GetFullPath(overrideConfigPath);
        try
        {
            if (!File.Exists(targetPath))
                return (false, string.Empty, string.Empty, targetPath);
            using var doc = JsonDocument.Parse(File.ReadAllText(targetPath, Encoding.UTF8));
            var root = doc.RootElement;
            var enabled = root.TryGetProperty("enabled", out var enEl) && enEl.ValueKind == JsonValueKind.True;
            var rawUrl = root.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? urlEl.GetString() ?? string.Empty
                : string.Empty;
            var apiKey = root.TryGetProperty("apiKey", out var keyEl) && keyEl.ValueKind == JsonValueKind.String
                ? keyEl.GetString() ?? string.Empty
                : string.Empty;
            var baseUrl = NormalizeRemoteGpuBaseUrl(rawUrl);
            return (enabled && baseUrl.Length > 0, baseUrl, apiKey.Trim(), targetPath);
        }
        catch
        {
            return (false, string.Empty, string.Empty, targetPath);
        }
    }

    internal static string BuildRemoteGpuLauncherBatchScript(
        string? llamaServerPath,
        string? mainModelPath,
        string? visionProjectorPath,
        int port = 8082,
        string? apiKey = null,
        int gpuLayers = 99,
        int parallelSlots = 3)
    {
        var resolvedPort = Math.Clamp(port <= 0 ? 8082 : port, 1, 65535);
        var resolvedNgl = Math.Clamp(gpuLayers, 0, 999);
        var resolvedSlots = Math.Clamp(parallelSlots <= 0 ? 3 : parallelSlots, 1, 16);
        var resolvedCtx = BankOcrGpuShareHostService.ResolveContextTokens(resolvedSlots);
        var llama = string.IsNullOrWhiteSpace(llamaServerPath) ? @"C:\PaddleOCR-VL\llama-server.exe" : llamaServerPath.Trim();
        var model = string.IsNullOrWhiteSpace(mainModelPath) ? @"C:\PaddleOCR-VL\PaddleOCR-VL-1.6-Q4_K_M.gguf" : mainModelPath.Trim();
        var mmproj = string.IsNullOrWhiteSpace(visionProjectorPath) ? @"C:\PaddleOCR-VL\mmproj-PaddleOCR-VL-1.6.gguf" : visionProjectorPath.Trim();
        var cleanKey = (apiKey ?? string.Empty).Trim();
        var keyFlag = cleanKey.Length > 0 ? $" --api-key \"{cleanKey.Replace("\"", "")}\"" : string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal");
        sb.AppendLine("title AAH Remote GPU OCR Server (PaddleOCR-VL)");
        sb.AppendLine("echo =====================================================================");
        sb.AppendLine("echo  AAH Remote GPU Server - PaddleOCR-VL 1.6 (Bank OCR + InvoiceVision)");
        sb.AppendLine("echo =====================================================================");
        sb.AppendLine($"set \"LLAMA_EXE={llama}\"");
        sb.AppendLine($"set \"MAIN_MODEL={model}\"");
        sb.AppendLine($"set \"MMPROJ={mmproj}\"");
        sb.AppendLine("echo Starting multi-slot llama-server on http://0.0.0.0:" + resolvedPort + "/v1 (-np " + resolvedSlots + " -c " + resolvedCtx + ") ...");
        sb.AppendLine("echo Tip: For built-in automatic sharing + InvoiceVision coexistence, enable AAH GPU Share Host in Settings.");
        sb.AppendLine("echo Press Ctrl+C in this window to stop the Remote GPU server.");
        sb.AppendLine("echo.");
        sb.AppendLine($"\"%LLAMA_EXE%\" -m \"%MAIN_MODEL%\" --mmproj \"%MMPROJ%\" -ngl {resolvedNgl} -np {resolvedSlots} -c {resolvedCtx} -fa on -ctk q8_0 -ctv q8_0 --host 0.0.0.0 --port {resolvedPort} --temp 0{keyFlag}");
        sb.AppendLine("pause");
        return sb.ToString();
    }

    internal static (bool Success, string ConfigPath, string Message) SyncInvoiceVisionRemoteGpuConfig(
        bool enabled,
        string? remoteGpuUrl,
        string? apiKey,
        string? overrideConfigPath = null)
    {
        var targetPath = string.IsNullOrWhiteSpace(overrideConfigPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InvoiceVisionChild",
                "remote_gpu.json")
            : Path.GetFullPath(overrideConfigPath);

        var baseUrl = NormalizeRemoteGpuBaseUrl(remoteGpuUrl);
        if (enabled && baseUrl.Length == 0)
            return (false, targetPath, "Remote GPU URL is empty; InvoiceVision remote_gpu.json was not enabled.");

        if (!enabled && !File.Exists(targetPath))
            return (true, targetPath, "InvoiceVision Remote GPU sharing is off.");

        try
        {
            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var healthTimeoutSec = 1.5;
            var fallbackToLocalCpu = true;
            if (File.Exists(targetPath))
            {
                try
                {
                    using var existing = JsonDocument.Parse(File.ReadAllText(targetPath, Encoding.UTF8));
                    if (existing.RootElement.TryGetProperty("healthTimeoutSec", out var ht) && ht.TryGetDouble(out var htv) && htv > 0)
                        healthTimeoutSec = htv;
                    if (existing.RootElement.TryGetProperty("fallbackToLocalCpu", out var fb) &&
                        (fb.ValueKind == JsonValueKind.True || fb.ValueKind == JsonValueKind.False))
                        fallbackToLocalCpu = fb.GetBoolean();
                }
                catch { }
            }

            var payload = new
            {
                enabled,
                url = baseUrl,
                apiKey = (apiKey ?? string.Empty).Trim(),
                healthTimeoutSec,
                fallbackToLocalCpu
            };
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(targetPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return (true, targetPath, enabled
                ? $"Synced InvoiceVision Remote GPU config ({baseUrl}) -> {targetPath}"
                : $"Disabled shared Remote GPU in InvoiceVision config ({targetPath}).");
        }
        catch (Exception ex)
        {
            return (false, targetPath, $"Could not sync InvoiceVision remote_gpu.json: {ex.Message}");
        }
    }

    public static void ShutdownWarmServer()
    {
        WarmLlamaServerLease? lease;
        lock (WarmServerGate)
        {
            lease = _warmServer;
            _warmServer = null;
        }
        lease?.Dispose();
    }

    internal static int ResolveThreadCount(string? performanceProfile, int processorCount)
    {
        var cpu = Math.Max(1, processorCount);
        var normalized = (performanceProfile ?? string.Empty).Trim();
        if (normalized.Equals("Eco", StringComparison.OrdinalIgnoreCase))
            return Math.Clamp(cpu / 8, 1, 2);
        if (normalized.Equals("Turbo", StringComparison.OrdinalIgnoreCase))
            return Math.Clamp((cpu * 3) / 4, 4, 12);
        return Math.Clamp(cpu / 2, 2, 6);
    }

    internal static int ResolveRemoteClientCpuThreads(string? performanceProfile, int processorCount)
    {
        var cpu = Math.Max(1, processorCount);
        var normalized = (performanceProfile ?? string.Empty).Trim();
        if (normalized.Equals("Eco", StringComparison.OrdinalIgnoreCase))
            return Math.Clamp(cpu / 4, 2, 4);
        if (normalized.Equals("Turbo", StringComparison.OrdinalIgnoreCase))
            return Math.Clamp(cpu - 1, 4, 12);
        return Math.Clamp(cpu - 2, 4, 10);
    }

    internal sealed record RemoteGpuProbeResult(
        bool IsHealthy,
        string NormalizedV1Url,
        string BaseUrl,
        string Detail,
        bool IsUnifiedGpuWorker,
        string WorkerVersion,
        string GpuName,
        bool BankOcrModelReady,
        bool BankOcrDownloading,
        int ParallelSlots = 1);

    internal static async Task<(bool IsHealthy, string NormalizedV1Url, string Detail)> ProbeRemoteGpuAsync(
        string rawUrl,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var detailed = await ProbeRemoteGpuDetailedAsync(rawUrl, apiKey, cancellationToken).ConfigureAwait(false);
        return (detailed.IsHealthy, detailed.NormalizedV1Url, detailed.Detail);
    }

    internal static HttpClient CreateDirectLanHttpClient(TimeSpan timeout, string? apiKey)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = timeout
        };
        var http = new HttpClient(handler)
        {
            Timeout = timeout
        };
        var cleanKey = (apiKey ?? string.Empty).Trim();
        if (cleanKey.Length > 0)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", cleanKey);
            http.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", cleanKey);
        }
        return http;
    }

    internal static async Task<RemoteGpuProbeResult> ProbeRemoteGpuDetailedAsync(
        string rawUrl,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var baseUrl = NormalizeRemoteGpuBaseUrl(rawUrl);
        if (baseUrl.Length == 0)
            return new(false, string.Empty, string.Empty, "Remote GPU server URL is empty.", false, string.Empty, string.Empty, false, false);

        var defaultV1 = baseUrl + "/v1";
        var perAttemptTimeout = TimeSpan.FromSeconds(3.5);
        const int maxAttempts = 3;
        var lastError = "did not respond within 3.5s";

        try
        {
            using var http = CreateDirectLanHttpClient(perAttemptTimeout, apiKey);

            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var attemptTimeoutCts = new CancellationTokenSource(perAttemptTimeout);
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, attemptTimeoutCts.Token);

                try
                {
                    using var healthResp = await http.GetAsync(baseUrl + "/health", attemptCts.Token).ConfigureAwait(false);
                    if (healthResp.IsSuccessStatusCode)
                    {
                        var body = await healthResp.Content.ReadAsStringAsync(attemptCts.Token).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(body) && body.TrimStart().StartsWith("{", StringComparison.Ordinal))
                        {
                            try
                            {
                                using var doc = JsonDocument.Parse(body);
                                var root = doc.RootElement;
                                var isAahGpuHost = root.TryGetProperty("aahGpuHost", out var aahEl) && aahEl.ValueKind == JsonValueKind.True;
                                if (isAahGpuHost)
                                {
                                    var workerVer = root.TryGetProperty("workerVersion", out var avEl) && avEl.ValueKind == JsonValueKind.String
                                        ? avEl.GetString() ?? string.Empty
                                        : string.Empty;
                                    var coexistMode = root.TryGetProperty("coexistenceMode", out var cmEl) && cmEl.ValueKind == JsonValueKind.String
                                        ? cmEl.GetString() ?? string.Empty
                                        : string.Empty;
                                    var gpuName = root.TryGetProperty("gpuName", out var gEl) && gEl.ValueKind == JsonValueKind.String
                                        ? gEl.GetString() ?? string.Empty
                                        : string.Empty;
                                    var bankReady = root.TryGetProperty("bankOcrModelReady", out var brEl) && brEl.ValueKind == JsonValueKind.True;
                                    var bankDl = root.TryGetProperty("bankOcrDownloading", out var bdEl) && bdEl.ValueKind == JsonValueKind.True;
                                    var parallelSlots = root.TryGetProperty("bankOcrParallelSlots", out var psEl) && psEl.TryGetInt32(out var psVal)
                                        ? Math.Clamp(psVal, 1, 16)
                                        : 1;
                                    var gpuLabel = string.IsNullOrWhiteSpace(gpuName) ? "GPU" : gpuName;
                                    var bankV1Url = baseUrl + "/bank-ocr/v1";

                                    if (bankReady)
                                    {
                                        var slotNote = parallelSlots > 1 ? $", {parallelSlots} parallel GPU slots" : string.Empty;
                                        var modeLabel = coexistMode.Equals("deferred_to_invoicevision", StringComparison.OrdinalIgnoreCase)
                                            ? $"AAH GPU Share Host ready (coexisting via InvoiceVision GPU Worker, {gpuLabel}{slotNote})"
                                            : $"AAH Standalone GPU Share Host ready ({gpuLabel}, PaddleOCR-VL-1.6{slotNote})";
                                        return new(true, bankV1Url, baseUrl, modeLabel,
                                            true, workerVer, gpuName, true, false, parallelSlots);
                                    }
                                    if (bankDl)
                                    {
                                        return new(false, bankV1Url, baseUrl,
                                            $"AAH GPU Share Host ({gpuLabel}) is downloading PaddleOCR-VL-1.6 in background; trying next GPU or local CPU.",
                                            true, workerVer, gpuName, false, true, parallelSlots);
                                    }
                                    return new(false, bankV1Url, baseUrl,
                                        $"AAH GPU Share Host ({gpuLabel}) models are not downloaded yet (click Download GPU Models on the GPU PC); trying next GPU or local CPU.",
                                        true, workerVer, gpuName, false, false, parallelSlots);
                                }
                                if (root.TryGetProperty("workerVersion", out var verEl) && verEl.ValueKind == JsonValueKind.String)
                                {
                                    var workerVer = verEl.GetString() ?? string.Empty;
                                    var gpuName = root.TryGetProperty("gpuName", out var gEl) && gEl.ValueKind == JsonValueKind.String
                                        ? gEl.GetString() ?? string.Empty
                                        : string.Empty;
                                    var bankReady = root.TryGetProperty("bankOcrModelReady", out var brEl) && brEl.ValueKind == JsonValueKind.True;
                                    var bankDl = root.TryGetProperty("bankOcrDownloading", out var bdEl) && bdEl.ValueKind == JsonValueKind.True;
                                    var parallelSlots = root.TryGetProperty("bankOcrParallelSlots", out var psEl) && psEl.TryGetInt32(out var psVal)
                                        ? Math.Clamp(psVal, 1, 16)
                                        : 1;
                                    var gpuLabel = string.IsNullOrWhiteSpace(gpuName) ? "GPU" : gpuName;
                                    var bankV1Url = baseUrl + "/bank-ocr/v1";

                                    if (bankReady)
                                    {
                                        var slotNote = parallelSlots > 1 ? $", {parallelSlots} parallel GPU slots" : string.Empty;
                                        return new(true, bankV1Url, baseUrl,
                                            $"Unified GPU Worker v{workerVer} ready ({gpuLabel}, PaddleOCR-VL-1.6{slotNote})",
                                            true, workerVer, gpuName, true, false, parallelSlots);
                                    }
                                    if (bankDl)
                                    {
                                        return new(false, bankV1Url, baseUrl,
                                            $"Unified GPU Worker v{workerVer} ({gpuLabel}) is downloading PaddleOCR-VL-1.6 in background; using local CPU until ready.",
                                            true, workerVer, gpuName, false, true, parallelSlots);
                                    }
                                    return new(false, bankV1Url, baseUrl,
                                        $"Unified GPU Worker v{workerVer} ({gpuLabel}) does not have PaddleOCR-VL-1.6 ready yet (update GPU worker to v2.10.19+); using local CPU.",
                                        true, workerVer, gpuName, false, false, parallelSlots);
                                }
                            }
                            catch
                            {
                                // Non-worker /health JSON (e.g. raw llama-server {"status":"ok"}).
                            }
                        }
                        var rawSlots = await TryProbeRawLlamaSlotsAsync(http, baseUrl, cancellationToken).ConfigureAwait(false);
                        var rawDetail = rawSlots > 1
                            ? $"HTTP {(int)healthResp.StatusCode} OK ({rawSlots} parallel GPU slots)"
                            : $"HTTP {(int)healthResp.StatusCode} OK";
                        return new(true, defaultV1, baseUrl, rawDetail, false, string.Empty, string.Empty, true, false, rawSlots);
                    }

                    lastError = $"HTTP {(int)healthResp.StatusCode}";
                    try
                    {
                        using var modelsTimeoutCts = new CancellationTokenSource(perAttemptTimeout);
                        using var modelsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, modelsTimeoutCts.Token);
                        using var modelsResp = await http.GetAsync(defaultV1 + "/models", modelsCts.Token).ConfigureAwait(false);
                        if (modelsResp.IsSuccessStatusCode)
                        {
                            var rawSlots = await TryProbeRawLlamaSlotsAsync(http, baseUrl, cancellationToken).ConfigureAwait(false);
                            var rawDetail = rawSlots > 1
                                ? $"HTTP {(int)modelsResp.StatusCode} OK ({rawSlots} parallel GPU slots)"
                                : $"HTTP {(int)modelsResp.StatusCode} OK";
                            return new(true, defaultV1, baseUrl, rawDetail, false, string.Empty, string.Empty, true, false, rawSlots);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Retry /health next attempt.
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    lastError = "timed out after 3.5s";
                }
                catch (Exception ex)
                {
                    lastError = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
                }

                if (attempt < maxAttempts)
                    await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                using var finalTimeoutCts = new CancellationTokenSource(perAttemptTimeout);
                using var finalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, finalTimeoutCts.Token);
                using var modelsResp = await http.GetAsync(defaultV1 + "/models", finalCts.Token).ConfigureAwait(false);
                if (modelsResp.IsSuccessStatusCode)
                {
                    var rawSlots = await TryProbeRawLlamaSlotsAsync(http, baseUrl, cancellationToken).ConfigureAwait(false);
                    var rawDetail = rawSlots > 1
                        ? $"HTTP {(int)modelsResp.StatusCode} OK ({rawSlots} parallel GPU slots)"
                        : $"HTTP {(int)modelsResp.StatusCode} OK";
                    return new(true, defaultV1, baseUrl, rawDetail, false, string.Empty, string.Empty, true, false, rawSlots);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch { }

            return new(false, defaultV1, baseUrl, $"Remote GPU health check failed after {maxAttempts} attempts ({lastError}).", false, string.Empty, string.Empty, false, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(false, defaultV1, baseUrl, ex.Message, false, string.Empty, string.Empty, false, false);
        }
    }

    private static async Task<int> TryProbeRawLlamaSlotsAsync(
        HttpClient http,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            using var slotsResp = await http.GetAsync(baseUrl + "/slots", linkedCts.Token).ConfigureAwait(false);
            if (!slotsResp.IsSuccessStatusCode) return 1;
            var body = await slotsResp.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith("[", StringComparison.Ordinal)) return 1;
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                return Math.Clamp(doc.RootElement.GetArrayLength(), 1, 16);
        }
        catch { }
        return 1;
    }

    internal static async Task TriggerRemoteWarmupAsync(
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return;
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2.5));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            using var http = CreateDirectLanHttpClient(TimeSpan.FromSeconds(2.5), apiKey);
            using var content = new StringContent("{\"role\":\"bank_ocr\"}", Encoding.UTF8, "application/json");
            using var _ = await http.PostAsync(baseUrl.TrimEnd('/') + "/warmup", content, linkedCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort prewarm only; never block or fail OCR.
        }
    }

    public Task<BankOcrRecognitionBatch> RecognizeAsync(
        IReadOnlyList<string> sourcePaths,
        BankAdvancedOcrRuntimeInfo runtime,
        string runRoot,
        Action<string>? progress,
        int timeoutMinutes,
        CancellationToken cancellationToken) =>
        RecognizeAsync(sourcePaths, runtime, runRoot, progress, timeoutMinutes, cancellationToken, null);

    public async Task<BankOcrRecognitionBatch> RecognizeAsync(
        IReadOnlyList<string> sourcePaths,
        BankAdvancedOcrRuntimeInfo runtime,
        string runRoot,
        Action<string>? progress,
        int timeoutMinutes,
        CancellationToken cancellationToken,
        BankOcrExecutionOptions? options)
    {
        if (GlobalRecognitionGate.CurrentCount == 0)
            progress?.Invoke("Bank OCR • another OCR job is active; waiting without starting a second engine");

        await GlobalRecognitionGate.WaitAsync(cancellationToken);
        try
        {
            return await RecognizeCoreAsync(
                sourcePaths,
                runtime,
                runRoot,
                progress,
                timeoutMinutes,
                cancellationToken,
                options);
        }
        finally
        {
            GlobalRecognitionGate.Release();
        }
    }

    private async Task<BankOcrRecognitionBatch> RecognizeCoreAsync(
        IReadOnlyList<string> sourcePaths,
        BankAdvancedOcrRuntimeInfo runtime,
        string runRoot,
        Action<string>? progress,
        int timeoutMinutes,
        CancellationToken cancellationToken,
        BankOcrExecutionOptions? options = null)
    {
        Directory.CreateDirectory(runRoot);
        var rawRoot = Path.Combine(runRoot, "RawRecognition");
        Directory.CreateDirectory(rawRoot);

        var manifestPath = Path.Combine(runRoot, "recognition_sources.json");
        var statusPath = Path.Combine(runRoot, "recognition_status.json");
        var resultPath = Path.Combine(runRoot, "recognition_result.json");
        var logPath = Path.Combine(runRoot, "recognition.log");
        var llamaStdout = Path.Combine(runRoot, "llama.stdout.log");
        var llamaStderr = Path.Combine(runRoot, "llama.stderr.log");

        await File.WriteAllTextAsync(
            manifestPath,
            JsonSerializer.Serialize(sourcePaths),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            cancellationToken);

        var effective = options ?? new BankOcrExecutionOptions();
        var threads = ResolveThreadCount(effective.PerformanceProfile, Environment.ProcessorCount);
        var isEcoProfile = effective.PerformanceProfile.Equals("Eco", StringComparison.OrdinalIgnoreCase);
        var enableMkldnn = !isEcoProfile;

        using var overallTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(Math.Clamp(timeoutMinutes, 5, 720)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, overallTimeout.Token);

        using var processJob = BankOcrJobObject.TryCreateKillOnClose();
        Process? server = null;
        Process? python = null;
        var warmJob = (BankOcrJobObject?)null;
        var leasedWarmServer = (WarmLlamaServerLease?)null;
        var serverStdoutBuffer = new StringBuilder();
        var serverStderrBuffer = new StringBuilder();
        var keepWarmRequested = effective.KeepWarmMinutes > 0;
        var batchSucceeded = false;

        try
        {
            var usingRemoteGpu = false;
            var usingUnifiedGpuWorker = false;
            var remoteParallelSlots = 1;
            var remoteGpuName = string.Empty;
            var selectedRemoteApiKey = string.Empty;
            var serverUrl = string.Empty;

            var remoteCandidates = new List<RemoteGpuEndpointCandidate>();
            var seenCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (effective.RemoteGpuCandidates is { Count: > 0 })
            {
                foreach (var candidate in effective.RemoteGpuCandidates)
                {
                    var normalized = NormalizeRemoteGpuBaseUrl(candidate.BaseUrl);
                    if (normalized.Length > 0 && seenCandidates.Add(normalized))
                        remoteCandidates.Add(candidate with { BaseUrl = normalized });
                }
            }
            if (effective.RemoteGpuEnabled && !string.IsNullOrWhiteSpace(effective.RemoteGpuUrl))
            {
                var normalized = NormalizeRemoteGpuBaseUrl(effective.RemoteGpuUrl);
                if (normalized.Length > 0 && seenCandidates.Add(normalized))
                    remoteCandidates.Insert(0, new RemoteGpuEndpointCandidate("Remote GPU", normalized, effective.RemoteGpuApiKey ?? string.Empty));
            }

            if (remoteCandidates.Count > 0)
            {
                foreach (var candidate in remoteCandidates)
                {
                    progress?.Invoke($"Bank OCR • checking {candidate.SourceLabel} ({candidate.BaseUrl})");
                    var probe = await ProbeRemoteGpuDetailedAsync(candidate.BaseUrl, candidate.ApiKey, linked.Token);
                    if (probe.IsHealthy)
                    {
                        usingRemoteGpu = true;
                        usingUnifiedGpuWorker = probe.IsUnifiedGpuWorker;
                        remoteParallelSlots = Math.Clamp(probe.ParallelSlots, 1, 16);
                        remoteGpuName = probe.GpuName;
                        selectedRemoteApiKey = (candidate.ApiKey ?? string.Empty).Trim();
                        serverUrl = probe.NormalizedV1Url;
                        progress?.Invoke($"Bank OCR • connected to {candidate.SourceLabel} ({serverUrl} • {probe.Detail})");
                        if (probe.IsUnifiedGpuWorker)
                        {
                            // Pre-load PaddleOCR-VL-1.6 in RTX VRAM while Python loads local layout models.
                            await TriggerRemoteWarmupAsync(probe.BaseUrl, selectedRemoteApiKey, linked.Token);
                        }
                        break;
                    }
                    else
                    {
                        progress?.Invoke($"Bank OCR • {candidate.SourceLabel} unavailable ({probe.Detail})");
                    }
                }

                if (!usingRemoteGpu)
                    progress?.Invoke("Bank OCR • no remote GPU available; falling back to local engine");
            }

            if (usingRemoteGpu)
                threads = ResolveRemoteClientCpuThreads(effective.PerformanceProfile, Environment.ProcessorCount);

            var vlMaxConcurrency = usingRemoteGpu ? Math.Clamp(remoteParallelSlots * 2, 2, 16) : 1;

            var serverJobOwned = false;
            var serverSignature = $"{runtime.LlamaServer}|{runtime.MainModel}|{runtime.VisionProjector}|{threads}|{effective.LocalGpuLayers}|{isEcoProfile}";
            if (!usingRemoteGpu)
            {
                if (!runtime.IsReady)
                    throw new InvalidOperationException(
                        "Remote GPU OCR server is unreachable and local PaddleOCR-VL llama-server/GGUF models are not installed on this PC.");
                if (keepWarmRequested)
                    leasedWarmServer = TryAcquireWarmServer(serverSignature);
                else
                    ShutdownWarmServer();

                if (leasedWarmServer is not null)
                {
                    server = leasedWarmServer.Process;
                    warmJob = leasedWarmServer.JobObject;
                    serverUrl = $"http://127.0.0.1:{leasedWarmServer.Port}/v1";
                    serverJobOwned = warmJob is not null;
                    progress?.Invoke($"Bank OCR • reusing warm local PaddleOCR-VL server (PID {server.Id}, port {leasedWarmServer.Port})");
                }
                else
                {
                    var port = GetFreePort();
                    serverUrl = $"http://127.0.0.1:{port}/v1";
                    progress?.Invoke(effective.LocalGpuLayers > 0
                        ? $"Bank OCR • starting local PaddleOCR-VL 1.6 engine (GPU offload -ngl {effective.LocalGpuLayers})"
                        : "Bank OCR • starting local PaddleOCR-VL 1.6 recognition engine");
                    var serverInfo = new ProcessStartInfo
                    {
                        FileName = runtime.LlamaServer,
                        WorkingDirectory = Path.GetDirectoryName(runtime.LlamaServer) ?? runtime.RootFolder,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    serverInfo.ArgumentList.Add("-m");
                    serverInfo.ArgumentList.Add(runtime.MainModel);
                    serverInfo.ArgumentList.Add("--mmproj");
                    serverInfo.ArgumentList.Add(runtime.VisionProjector);
                    serverInfo.ArgumentList.Add("--host");
                    serverInfo.ArgumentList.Add("127.0.0.1");
                    serverInfo.ArgumentList.Add("--port");
                    serverInfo.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
                    serverInfo.ArgumentList.Add("--temp");
                    serverInfo.ArgumentList.Add("0");
                    serverInfo.ArgumentList.Add("--threads");
                    serverInfo.ArgumentList.Add(threads.ToString(CultureInfo.InvariantCulture));
                    if (effective.LocalGpuLayers > 0)
                    {
                        serverInfo.ArgumentList.Add("-ngl");
                        serverInfo.ArgumentList.Add(effective.LocalGpuLayers.ToString(CultureInfo.InvariantCulture));
                    }

                    server = new Process { StartInfo = serverInfo, EnableRaisingEvents = true };
                    server.OutputDataReceived += (_, args) => AppendBoundedLogLine(serverStdoutBuffer, args.Data);
                    server.ErrorDataReceived += (_, args) => AppendBoundedLogLine(serverStderrBuffer, args.Data);
                    if (!server.Start())
                        return BankOcrRecognitionBatch.Failed("llama.cpp could not be started.", logPath, statusPath, resultPath);
                    server.BeginOutputReadLine();
                    server.BeginErrorReadLine();
                    if (isEcoProfile) TrySetBelowNormal(server);
                    if (keepWarmRequested)
                    {
                        warmJob = BankOcrJobObject.TryCreateKillOnClose();
                        serverJobOwned = warmJob?.TryAssign(server) ?? false;
                    }
                    else
                    {
                        serverJobOwned = processJob?.TryAssign(server) ?? false;
                    }

                    await WaitForPortAsync(port, server, linked.Token);
                    leasedWarmServer = keepWarmRequested
                        ? new WarmLlamaServerLease(server, port, serverSignature, warmJob)
                        : null;

                    progress?.Invoke("Bank OCR • llama.cpp ready; loading PaddleOCR-VL layout/recognition models");
                }
            }

            var modelProfile = Path.Combine(runtime.RootFolder, "_model_profile");
            // Same behavior as the standalone Bank OCR worker: the cache/profile folder
            // is working state, not an installation prerequisite.
            Directory.CreateDirectory(modelProfile);
            var scriptPath = Path.Combine(runRoot, "recognition_bridge.py");
            await File.WriteAllTextAsync(scriptPath, RecognitionPython, new UTF8Encoding(false), cancellationToken);
            var pythonInfo = new ProcessStartInfo
            {
                FileName = runtime.PythonExecutable,
                WorkingDirectory = runtime.RootFolder,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            pythonInfo.Environment["AAH_BANK_OCR_MKLDNN"] = enableMkldnn ? "1" : "0";
            pythonInfo.Environment["AAH_BANK_OCR_SKIP_PDF_UNWARP"] = effective.SkipPdfUnwarping ? "1" : "0";
            pythonInfo.Environment["AAH_BANK_OCR_SKIP_FLAT_IMAGE_UNWARP"] = effective.SkipFlatImageUnwarping ? "1" : "0";
            pythonInfo.Environment["AAH_BANK_OCR_USE_REMOTE_GPU"] = usingRemoteGpu ? "1" : "0";
            pythonInfo.Environment["AAH_BANK_OCR_USE_QUEUES"] = usingRemoteGpu ? "1" : "0";
            pythonInfo.Environment["AAH_BANK_OCR_GPU_PARALLEL_SLOTS"] = usingRemoteGpu ? remoteParallelSlots.ToString(CultureInfo.InvariantCulture) : "1";
            pythonInfo.Environment["AAH_BANK_OCR_VL_MAX_CONCURRENCY"] = vlMaxConcurrency.ToString(CultureInfo.InvariantCulture);
            pythonInfo.Environment["AAH_BANK_OCR_RAM_RESERVE_MB"] = "2560";
            pythonInfo.Environment["AAH_BANK_OCR_PER_PHOTO_BUDGET_MB"] = "48";
            pythonInfo.Environment["AAH_BANK_OCR_MAX_IMAGE_EDGE"] = "2400";
            if (usingRemoteGpu && !string.IsNullOrWhiteSpace(selectedRemoteApiKey))
                pythonInfo.Environment["AAH_BANK_OCR_API_KEY"] = selectedRemoteApiKey;
            pythonInfo.ArgumentList.Add(scriptPath);
            pythonInfo.ArgumentList.Add(manifestPath);
            pythonInfo.ArgumentList.Add(rawRoot);
            pythonInfo.ArgumentList.Add(statusPath);
            pythonInfo.ArgumentList.Add(serverUrl);
            pythonInfo.ArgumentList.Add(threads.ToString(CultureInfo.InvariantCulture));
            pythonInfo.ArgumentList.Add(modelProfile);
            pythonInfo.ArgumentList.Add(resultPath);

            python = new Process { StartInfo = pythonInfo, EnableRaisingEvents = true };
            if (!python.Start())
                return BankOcrRecognitionBatch.Failed("The configured Python runtime could not be started.", logPath, statusPath, resultPath);
            if (isEcoProfile) TrySetBelowNormal(python);
            var pythonJobOwned = processJob?.TryAssign(python) ?? false;
            var allOwned = usingRemoteGpu ? pythonJobOwned : (serverJobOwned && pythonJobOwned);
            var remoteTag = usingRemoteGpu
                ? (string.IsNullOrWhiteSpace(remoteGpuName) ? "Remote GPU" : $"Remote GPU ({remoteGpuName})")
                : $"llama PID {server!.Id}";
            progress?.Invoke(
                $"Bank OCR • engine running • Python PID {python.Id} • {remoteTag} • {threads} CPU thread(s) ({effective.PerformanceProfile})" +
                (allOwned ? " • Windows job-owned" : " • process-tree fallback"));

            var ownershipPath = Path.Combine(runRoot, "process_ownership.json");
            await File.WriteAllTextAsync(
                ownershipPath,
                JsonSerializer.Serialize(new
                {
                    aah_pid = Environment.ProcessId,
                    python_pid = python.Id,
                    llama_pid = server?.Id ?? 0,
                    remote_gpu = usingRemoteGpu,
                    remote_gpu_unified = usingUnifiedGpuWorker,
                    remote_gpu_parallel_slots = remoteParallelSlots,
                    vl_rec_max_concurrency = vlMaxConcurrency,
                    remote_gpu_url = usingRemoteGpu ? serverUrl : string.Empty,
                    remote_gpu_name = remoteGpuName,
                    skip_flat_image_unwarp = effective.SkipFlatImageUnwarping,
                    use_queues = usingRemoteGpu,
                    performance_profile = effective.PerformanceProfile,
                    local_gpu_layers = effective.LocalGpuLayers,
                    python_path = runtime.PythonExecutable,
                    llama_path = runtime.LlamaServer,
                    cpu_threads = threads,
                    windows_job_owned = allOwned,
                    started_utc = DateTime.UtcNow
                }, new JsonSerializerOptions { WriteIndented = true }),
                CancellationToken.None);

            var stdoutTask = python.StandardOutput.ReadToEndAsync(linked.Token);
            var stderrTask = python.StandardError.ReadToEndAsync(linked.Token);
            var waitTask = python.WaitForExitAsync(linked.Token);
            var lastStatus = string.Empty;

            while (!waitTask.IsCompleted)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(700), linked.Token);
                var message = ReadStatusMessage(statusPath);
                if (message.Length > 0 && !message.Equals(lastStatus, StringComparison.Ordinal))
                {
                    lastStatus = message;
                    progress?.Invoke(message);
                }
            }
            await waitTask;

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            await File.WriteAllTextAsync(
                logPath,
                $"PRODUCTION RECOGNITION STDOUT{Environment.NewLine}{stdout}{Environment.NewLine}{Environment.NewLine}PRODUCTION RECOGNITION STDERR{Environment.NewLine}{stderr}",
                CancellationToken.None);

            if (python.ExitCode != 0 || !File.Exists(resultPath))
            {
                var useful = ReadStatusMessage(statusPath);
                if (useful.Length == 0) useful = LastUsefulLine(stderr);
                if (useful.Length == 0) useful = $"PaddleOCR-VL recognition stopped with exit code {python.ExitCode}.";
                return BankOcrRecognitionBatch.Failed(useful, logPath, statusPath, resultPath);
            }

            var batch = ReadRecognitionResult(resultPath, logPath, statusPath);
            if (batch.Pages.Count == 0)
                return BankOcrRecognitionBatch.Failed("PaddleOCR-VL recognition produced no raw page JSON.", logPath, statusPath, resultPath);

            batchSucceeded = true;
            progress?.Invoke($"Bank OCR • raw recognition complete ({batch.Pages.Count:N0} page(s)); AAH verification starting");
            return batch;
        }
        catch (OperationCanceledException) when (overallTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            TryKill(python);
            if (leasedWarmServer is not null) leasedWarmServer.Dispose();
            else
            {
                TryKill(server);
                warmJob?.Dispose();
            }
            return BankOcrRecognitionBatch.Failed($"Bank OCR recognition exceeded {timeoutMinutes:N0} minute(s).", logPath, statusPath, resultPath);
        }
        finally
        {
            // Process.Dispose() does NOT terminate a running child. Always kill Python;
            // keep local llama.cpp warm ONLY when KeepWarmMinutes > 0 succeeded without cancellation.
            TryKill(python);
            python?.Dispose();

            var keptWarm = false;
            if (keepWarmRequested && batchSucceeded && !cancellationToken.IsCancellationRequested &&
                leasedWarmServer is { Process.HasExited: false })
            {
                StoreWarmServer(leasedWarmServer, effective.KeepWarmMinutes);
                keptWarm = true;
                progress?.Invoke($"Bank OCR • Python stopped • keeping local llama.cpp server warm for {effective.KeepWarmMinutes} min idle timeout");
            }
            else if (leasedWarmServer is not null)
            {
                leasedWarmServer.Dispose();
                progress?.Invoke("Bank OCR • recognition engine stopped • owned Python/llama processes released");
            }
            else
            {
                TryKill(server);
                server?.Dispose();
                warmJob?.Dispose();
                progress?.Invoke("Bank OCR • recognition engine stopped • owned Python/llama processes released");
            }

            if (!keptWarm)
            {
                if (serverStdoutBuffer.Length > 0)
                {
                    try { await File.WriteAllTextAsync(llamaStdout, serverStdoutBuffer.ToString(), CancellationToken.None); } catch { }
                }
                if (serverStderrBuffer.Length > 0)
                {
                    try { await File.WriteAllTextAsync(llamaStderr, serverStderrBuffer.ToString(), CancellationToken.None); } catch { }
                }
            }
        }
    }

    private static void TrySetBelowNormal(Process process)
    {
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch { }
    }

    private static BankOcrRecognitionBatch ReadRecognitionResult(string path, string logPath, string statusPath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var root = document.RootElement;
        var pages = new List<BankOcrRecognitionPage>();
        var errors = new List<string>();

        if (root.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in records.EnumerateArray())
            {
                pages.Add(new BankOcrRecognitionPage
                {
                    Id = Text(item, "id"),
                    SourcePath = Text(item, "source"),
                    SourceIndex = Number(item, "source_index"),
                    SourcePage = Number(item, "source_page"),
                    JsonPath = Text(item, "json_path")
                });
            }
        }

        if (root.TryGetProperty("source_errors", out var sourceErrors) && sourceErrors.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sourceErrors.EnumerateArray())
            {
                var source = Text(item, "source");
                var error = Text(item, "error");
                errors.Add(source.Length > 0 ? $"{Path.GetFileName(source)}: {error}" : error);
            }
        }

        return new BankOcrRecognitionBatch
        {
            WasSuccessful = pages.Count > 0,
            Pages = pages,
            SourceErrors = errors,
            LogPath = logPath,
            StatusPath = statusPath,
            ResultPath = path
        };
    }

    private static async Task WaitForPortAsync(int port, Process server, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        while (started.Elapsed < TimeSpan.FromMinutes(3))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (server.HasExited)
                throw new InvalidOperationException($"llama.cpp exited during startup with code {server.ExitCode}.");
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", port, cancellationToken);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(400, cancellationToken);
            }
        }
        throw new TimeoutException("Timed out waiting for the local PaddleOCR-VL llama.cpp server.");
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try { return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private static string ReadStatusMessage(string statusPath)
    {
        try
        {
            if (!File.Exists(statusPath)) return string.Empty;
            using var document = JsonDocument.Parse(File.ReadAllText(statusPath, Encoding.UTF8));
            return Text(document.RootElement, "message");
        }
        catch { return string.Empty; }
    }

    private static string Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return string.Empty;
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
    }

    private static int Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) ? number : 0;
    }

    private static string LastUsefulLine(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .LastOrDefault(line => line.Length > 0) ?? string.Empty;

    private static void TryKill(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static void AppendBoundedLogLine(StringBuilder sb, string? line)
    {
        if (line is null) return;
        lock (sb)
        {
            if (sb.Length < 256_000)
                sb.AppendLine(line);
        }
    }

    private static WarmLlamaServerLease? TryAcquireWarmServer(string expectedSignature)
    {
        WarmLlamaServerLease? lease;
        lock (WarmServerGate)
        {
            lease = _warmServer;
            _warmServer = null;
        }
        if (lease is null) return null;
        lease.CancelIdleTimer();

        var healthy = false;
        try
        {
            if (lease.Signature.Equals(expectedSignature, StringComparison.OrdinalIgnoreCase) &&
                !lease.Process.HasExited)
            {
                using var probe = new TcpClient();
                var connect = probe.ConnectAsync("127.0.0.1", lease.Port);
                healthy = connect.Wait(400) && probe.Connected;
            }
        }
        catch { healthy = false; }

        if (healthy) return lease;
        lease.Dispose();
        return null;
    }

    private static void StoreWarmServer(WarmLlamaServerLease lease, int idleMinutes)
    {
        WarmLlamaServerLease? previous;
        lock (WarmServerGate)
        {
            previous = _warmServer;
            _warmServer = lease;
            lease.ScheduleIdleShutdown(TimeSpan.FromMinutes(Math.Clamp(idleMinutes, 1, 30)));
        }
        if (previous is not null && !ReferenceEquals(previous, lease))
            previous.Dispose();
    }

    private sealed class WarmLlamaServerLease : IDisposable
    {
        private Timer? _idleTimer;
        private int _disposed;

        public WarmLlamaServerLease(Process process, int port, string signature, BankOcrJobObject? jobObject)
        {
            Process = process;
            Port = port;
            Signature = signature;
            JobObject = jobObject;
        }

        public Process Process { get; }
        public int Port { get; }
        public string Signature { get; }
        public BankOcrJobObject? JobObject { get; }

        public void CancelIdleTimer()
        {
            try { _idleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); } catch { }
        }

        public void ScheduleIdleShutdown(TimeSpan delay)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _idleTimer ??= new Timer(_ => ShutdownWarmServer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            try { _idleTimer.Change(delay, Timeout.InfiniteTimeSpan); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _idleTimer?.Dispose(); } catch { }
            _idleTimer = null;
            TryKill(Process);
            try { Process.Dispose(); } catch { }
            try { JobObject?.Dispose(); } catch { }
        }
    }
}

internal sealed class BankOcrExecutionOptions
{
    public bool RemoteGpuEnabled { get; init; }
    public string RemoteGpuUrl { get; init; } = string.Empty;
    public string RemoteGpuApiKey { get; init; } = string.Empty;
    public IReadOnlyList<RemoteGpuEndpointCandidate>? RemoteGpuCandidates { get; init; }
    public string PerformanceProfile { get; init; } = "Balanced";
    public int LocalGpuLayers { get; init; }
    public bool SkipPdfUnwarping { get; init; } = true;
    public bool SkipFlatImageUnwarping { get; init; } = true;
    public int KeepWarmMinutes { get; init; }
}

internal sealed class BankOcrRecognitionBatch
{
    public bool WasSuccessful { get; set; }
    public IReadOnlyList<BankOcrRecognitionPage> Pages { get; set; } = [];
    public IReadOnlyList<string> SourceErrors { get; set; } = [];
    public string LogPath { get; set; } = string.Empty;
    public string StatusPath { get; set; } = string.Empty;
    public string ResultPath { get; set; } = string.Empty;
    public string FailureMessage { get; set; } = string.Empty;

    public static BankOcrRecognitionBatch Failed(string message, string logPath, string statusPath, string resultPath) =>
        new()
        {
            FailureMessage = message,
            LogPath = logPath,
            StatusPath = statusPath,
            ResultPath = resultPath,
            WasSuccessful = false
        };
}

internal sealed class BankOcrRecognitionPage
{
    public string Id { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public int SourceIndex { get; set; }
    public int SourcePage { get; set; }
    public string JsonPath { get; set; } = string.Empty;
}
