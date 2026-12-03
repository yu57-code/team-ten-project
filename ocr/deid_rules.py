import re
import unicodedata


CLINICAL_FIELDS = {
    "height": "Height|身高", "weight": "Weight|體重|体重", "bsa": "BSA|Body Surface Area|體表面積|体表面积",
    "spo2": "SpO2|Oxygen Saturation|血氧飽和度|血氧饱和度|血氧",
    "hr": "HR|Heart Rate|Pulse|心率|心跳|脈搏|脉搏", "bp": "BP|Blood Pressure|血壓|血压",
    "rr": "RR|Respiratory Rate|呼吸頻率|呼吸频率|呼吸速率", "temp": "Temp(?:erature)?|體溫|体温",
    "time": "Time|時間|时间", "sys": "Sys(?:tolic)?|收縮壓|收缩压", "dias": "Dias(?:tolic)?|舒張壓|舒张压",
    "mean": "Mean|MAP|平均壓|平均压", "insp_co2": "Insp(?:ired)?\\s+CO2|吸氣二氧化碳|吸气二氧化碳",
    "exp_co2": "Exp(?:ired)?\\s+CO2|呼氣二氧化碳|呼气二氧化碳",
    "a_wave": "A\\s+Wave|A\\s*[波浪]", "v_wave": "V\\s+Wave|V\\s*[波浪]",
    "max_dpdt": "Max\\s+dp\\s*/\\s*dt|最大壓力變化率|最大压力变化率",
}
CLINICAL_LABEL = re.compile(
    r"^\s*(?:" + "|".join(f"(?P<{key}>{aliases})" for key, aliases in CLINICAL_FIELDS.items())
    + r")(?!\w)\s*[:：]?\s*", re.I,
)
CLINICAL_TABLE = re.compile(r"\s*(?:Vital Signs|Pressure Summary|生命徵象|生命体征|壓力摘要|压力摘要)\s*[:：]?\s*", re.I)
CLINICAL_WEAK_ENTITIES = {"PHONE_NUMBER", "MRN", "PERSON"}
CLINICAL_UNITS = {
    "height": r"cm|m|in|ft|公分|厘米|公尺",
    "weight": r"kg|g|lb[s]?|公斤|千克",
    "bsa": r"m\s*(?:\^?2)|平方公尺|平方米",
    "spo2": r"%", "hr": r"bpm|beats?/min|次/分", "rr": r"rpm|breaths?/min|次/分",
    "temp": r"°?\s*[CF]|℃|℉|度",
    "sys": r"mmHg|kPa|毫米汞柱", "dias": r"mmHg|kPa|毫米汞柱",
    "mean": r"mmHg|kPa|毫米汞柱", "insp_co2": r"mmHg|kPa|%", "exp_co2": r"mmHg|kPa|%",
    "a_wave": r"mmHg|kPa", "v_wave": r"mmHg|kPa", "max_dpdt": r"mmHg\s*/\s*s(?:ec)?|kPa/s",
}


def clinical_field(text):
    label = CLINICAL_LABEL.match(text)
    if label is None:
        return None
    field, end = label.lastgroup, label.end()
    if text[end:end + 1] in {"/", "／"}:
        alias = CLINICAL_LABEL.match(text[end + 1:])
        if alias is None or alias.lastgroup != field:
            return None
        end += alias.end() + 1
    unit = re.match(r"\(\s*(" + CLINICAL_UNITS.get(field, r"(?!)") + r")\s*\)\s*",
                    text[end:], re.I)
    if unit:
        end += unit.end()
    return field, end


def is_clinical_value(field, text):
    value = unicodedata.normalize("NFKC", text).strip()
    if field == "time":
        return re.fullmatch(r"(?:[01]?\d|2[0-3]):[0-5]\d(?::[0-5]\d)?(?:\s*[AP]M)?", value, re.I) is not None
    if field == "bp":
        return re.fullmatch(r"\d{1,3}\s*/\s*\d{1,3}(?:\s*(?:mmHg|kPa|毫米汞柱))?", value, re.I) is not None
    return re.fullmatch(r"[+-]?\d{1,4}(?:\.\d+)?(?:\s*(?:" +
                        CLINICAL_UNITS[field] + r"))?", value, re.I) is not None


NATIONAL_ID_LABEL = (
    r"身[分份][證证](?:字[號号]|[號号][碼码]?)?"
    r"|national\s+id(?:\s+(?:number|no\.?))?"
)

CHINESE_STUDY_ID_LABEL = r"檢查單號|檢查編號|檢查號碼|檢查號"
ENGLISH_STUDY_ID_LABEL = r"(?:study|accession|exam)\s+(?:number|no\.?|id)(?!\w)"
STUDY_ID_LABEL = rf"{CHINESE_STUDY_ID_LABEL}|{ENGLISH_STUDY_ID_LABEL}"
CHINESE_NUMBER_LABEL = r"報告編號|編號"
ENGLISH_ORDER_LABEL = r"order\s+(?:number|no\.?|id)(?!\w)"


def paired_label(aliases):
    alias = rf"(?:{aliases})(?![A-Za-z])"
    return rf"{alias}\s*/\s*{alias}"


def is_mrn_value(value):
    """Mirror MrnFormat.IsValid without changing the identifier text."""
    return (
        1 <= len(value) <= 50
        and (value[0].isalpha() or value[0].isdecimal())
        and all(char.isalpha() or char.isdecimal() or char in "._/-" for char in value)
    )


def is_mrn_placeholder(value):
    return value.casefold() in {"unknown", "none", "missing", "n/a"}


MEDICAL_MEASUREMENT = re.compile(
    r"\s*(?:(?:BP|血壓)\s*[:：]?\s*[0-9]{2,3}\s*/\s*[0-9]{2,3}(?:\s*mmHg)?"
    r"|(?:HR|心率|脈搏)\s*[:：]?\s*[0-9]{1,3}\s*bpm"
    r"|SpO2\s*[:：]?\s*[0-9]{1,3}\s*%)\s*",
    re.I | re.ASCII,
)


def is_report_heading(text):
    return re.fullmatch(
        r"\s*(?:vital signs|lab results|laboratory results|radiology report|clinical findings|"
        r"影像報告|檢驗結果|生命徵象)\s*[:：]?\s*", text, re.I
    ) is not None


def is_name_initial(value):
    return re.fullmatch(r"[A-Z]\.", value) is not None


# =====================================================
# 1. 個資欄位標籤
#    (標籤正規表示式, 標準標籤文字, 對應個資類型)
# =====================================================

PII_FIELD_LABELS = [
    (
        r"(?:patient|pt\.?)\s*name|病人姓名|患者姓名|病患姓名",
        "Patient Name",
        "PATIENT_NAME",
    ),
    (
        # 單獨的 Name / 姓名：需配合「病人資料」區段才視為病人姓名
        r"姓\s*名|name",
        "Name",
        "PERSON",
    ),
    (
        r"(?<!\w)mrn|medical\s+record\s+(?:number|no\.?)|chart\s+(?:number|no\.?)"
        r"|病歷號碼|病歷號",
        "MRN",
        "MRN",
    ),
    (
        NATIONAL_ID_LABEL,
        "身分證字號",
        "TW_NATIONAL_ID",
    ),
    (
        r"date\s+of\s+birth|dob|birth\s*date|birthday|出生日期|生日",
        "Date of Birth",
        "DATE_OF_BIRTH",
    ),
    (
        r"(?:study|exam(?:ination)?|visit|admission|procedure)\s+date"
        r"|檢查日期|就診日期|住院日期|入院日期|手術日期",
        "Study Date",
        "VISIT_DATE",
    ),
    (
        STUDY_ID_LABEL,
        "Study Number",
        "STUDY_ID",
    ),
    (
        r"phone|tel\.?|telephone|mobile|聯絡電話|電話|手機",
        "Phone",
        "PHONE_NUMBER",
    ),
    (
        r"e-?mail|電子郵件",
        "Email",
        "EMAIL_ADDRESS",
    ),
    (
        r"address|地址|住址",
        "Address",
        "ADDRESS",
    ),
]

# A bare Name keeps its original policy. A pair containing an explicit patient
# alias inherits the explicit patient-name semantics in either order.
PATIENT_ALIAS_PAIR = paired_label(PII_FIELD_LABELS[0][0] + "|" + PII_FIELD_LABELS[1][0])
PAIRED_PII_LABELS = [
    (PATIENT_ALIAS_PAIR, "Patient Name", "PATIENT_NAME"),
    *((paired_label(pattern), canonical, entity)
      for pattern, canonical, entity in PII_FIELD_LABELS if entity not in {"PATIENT_NAME", "PERSON", "STUDY_ID"}),
]

# 非個資欄位標籤：用來判斷「下一個欄位開始」
NON_PII_FIELD_LABELS = (
    r"age|gender|sex|height|weight|bmi|bsa|blood\s+type"
    r"|年[齡龄]|性[別别]|科[別别]|身高|體重|血型"
    r"|report\s+date|報告日期|report\s+type|報告類型|報告種類"
)
PAIRED_BOUNDARY_LABELS = "|".join(paired_label(aliases) for aliases in (
    r"gender|sex|性[別别]", r"age|年[齡龄]",
    r"report\s+date|報告日期", r"report\s+type|報告類型|報告種類",
))

# Keep identifier boundaries even when the label alone does not identify a study.
NUMBER_FIELD_RE = re.compile(
    rf"(?:{CHINESE_STUDY_ID_LABEL})"
    rf"|(?<!\w)(?:{ENGLISH_STUDY_ID_LABEL}|{ENGLISH_ORDER_LABEL})"
    rf"|(?<!\S)(?:{CHINESE_NUMBER_LABEL})",
    re.IGNORECASE,
)
INLINE_PII_FIELD_RE = re.compile(
    r"(?<![A-Za-z])(?:" + "|".join(
        pattern for pattern, _, entity in PII_FIELD_LABELS if entity != "STUDY_ID"
    ) + r")(?=\s*[:：])|(?<!\w)mrn(?!\w)(?=\s|[:：]|$)",
    re.IGNORECASE,
)
# 姓名後方不可能接續的欄位字詞（避免英文姓名吃到下一個欄位）
NAME_STOP_WORDS = (
    r"Age|Gender|Sex|Male|Female|MRN|Height|Weight|Study|Date|Phone|Tel"
    r"|Email|Address|Years|Dr|MD"
)

# 病人資料區段標題
PATIENT_SECTION_RE = re.compile(
    r"^\s*(?:patient\s+(?:information|info|data|details|profile)"
    r"|病人資料|病患資料|病人基本資料|病患基本資料|基本資料)\s*[:：]?\s*$",
    re.IGNORECASE,
)

# 一般區段標題的常見字尾
SECTION_TITLE_RE = re.compile(
    r"(?:information|summary|findings|signs|procedure|procedures"
    r"|medication|medications|history|diagnosis|impression|staff"
    r"|personnel|report|結果|摘要|紀錄|資料|人員)\s*(?:\([^)]*\))?\s*$",
    re.IGNORECASE,
)

# 醫師職稱：避免被當成姓名
STAFF_ROLE_WORDS = {
    "主治", "住院", "值班", "主任", "總", "實習", "專科", "會診",
    "主刀", "執行", "報告", "審核", "簽核", "檢查", "操作", "負責",
}


# =====================================================
# 2. 醫療術語
#    - 避免 spaCy 將醫療術語誤判為人名
#    - 去識別化後檢查醫療資訊是否保留
# =====================================================

MEDICAL_TERMS = [
    "Vital Signs", "Pressure Summary", "Coronary Findings", "Coronary",
    "Findings", "Summary", "Procedure", "Diagnosis", "Impression",
    "LAD", "LCX", "RCA", "LM", "LMCA", "OM", "PDA", "PLV", "D1", "D2",
    "stenosis", "occlusion", "PCI", "PTCA", "CABG", "Stent", "stent",
    "implantation", "Balloon", "Inflation", "Deployment", "Dilatation",
    "Predilatation", "Postdilatation", "Catheter", "Guide", "Wire",
    "Sheath", "Radial", "Femoral", "Heparin", "Nitroglycerin",
    "Contrast", "Aspirin", "Clopidogrel", "Ticagrelor",
    "Pressure", "Systolic", "Diastolic", "Mean", "Heart", "Rate",
    "SpO2", "HR", "BP", "RR", "Temp", "ECG", "EKG", "mmHg", "BPM",
    "Aorta", "Artery", "Ventricle", "LV", "RV", "LVEDP", "AO",
    "Lesion", "Vessel", "Size", "Time", "Event", "Device", "Name",
    "Resolute", "Onyx", "Xience", "Promus", "Synergy", "Orsiro",
    "Ultimaster", "Firehawk", "Sprinter", "Emerge", "Euphora", "NC",
    "TIMI", "FFR", "IVUS", "OCT", "Mild", "Moderate", "Severe",
    "Normal", "Total", "Left", "Right", "Proximal", "Mid", "Distal",
]

MEDICAL_TERM_SET = {
    term.lower()
    for term in MEDICAL_TERMS
}


# =====================================================
# 3. 個資類型處理規則
# =====================================================

# 專案已明確需要遮蔽
MASK_ENTITIES = {
    "PATIENT_NAME",
    "PERSON",
    "MRN",
    "TW_NATIONAL_ID",
    "EMAIL_ADDRESS",
    "PHONE_NUMBER",
    "ADDRESS",
}

# 專案尚未定義規則：先保守遮蔽，並標記待確認
POLICY_PENDING_ENTITIES = set()

# 專案規則：保留不遮蔽
KEEP_ENTITIES = {
    "STUDY_ID",
    "DATE_OF_BIRTH",
    "VISIT_DATE",
    "INSTITUTION_NAME",
    "MEDICAL_STAFF_NAME",
}

# 遮蔽後不可殘留的必要個資：無法定位時停止自動遮蔽
CRITICAL_LABEL_ENTITIES = {
    "PATIENT_NAME",
    "MRN",
    "TW_NATIONAL_ID",
}


# =====================================================
# 4. 共用工具
# =====================================================

def match_field_label(text):
    """
    檢查文字是否以欄位標籤開頭。

    回傳 (標準標籤, 個資類型, 標籤結束位置)；
    非個資標籤回傳 (None, None, 結束位置)；找不到回傳 None。
    """

    for pattern, canonical, entity in PAIRED_PII_LABELS + PII_FIELD_LABELS:

        boundary = "" if entity == "STUDY_ID" else r"(?![A-Za-z])"
        match = re.match(
            rf"^\s*(?:{pattern}){boundary}\s*[:：]?\s*",
            text,
            re.IGNORECASE,
        )

        if match:
            if pattern == PATIENT_ALIAS_PAIR and not re.search(PII_FIELD_LABELS[0][0], match[0], re.I):
                return "Name", "PERSON", match.end()
            return canonical, entity, match.end()

    match = re.match(
        rf"^\s*(?:{PAIRED_BOUNDARY_LABELS}|(?:{NON_PII_FIELD_LABELS})(?![A-Za-z])"
        rf"|{CHINESE_NUMBER_LABEL}|{ENGLISH_ORDER_LABEL})\s*[:：]?\s*",
        text,
        re.IGNORECASE,
    )

    if match:
        return None, None, match.end()

    return None


def normalize_for_compare(text):
    """
    比對個資殘留用：全形轉半形、轉小寫、移除空白與標點。
    """

    import unicodedata

    text = unicodedata.normalize("NFKC", text).lower()

    return re.sub(r"[\W_]+", "", text)


def find_medical_terms(texts):
    """
    回傳文字中出現的醫療術語（不含個資）。
    """

    joined = "\n".join(texts)

    found = []

    for term in MEDICAL_TERMS:

        if re.search(
            rf"(?<![A-Za-z]){re.escape(term)}(?![A-Za-z])",
            joined,
        ):
            found.append(term)

    return sorted(set(found))
