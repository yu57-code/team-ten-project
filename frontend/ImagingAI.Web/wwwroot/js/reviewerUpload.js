const options = { credentials: "same-origin", mode: "same-origin", cache: "no-store", redirect: "error" };

async function read(response) {
    return { status: response.status, body: await response.text() };
}

export async function get(path) {
    return read(await fetch(path, { ...options, signal: AbortSignal.timeout(10000) }));
}

export async function upload(stream, fileName, mrn, reportType, confirmSyntheticCase, allowAiTransfer, allowTextFallback) {
    const file = new Blob([await stream.arrayBuffer()]);
    const csrf = await fetch("/api/reviewer/csrf", { ...options, signal: AbortSignal.timeout(10000) });
    if (!csrf.ok) return read(csrf);
    const { requestToken } = await csrf.json();
    if (typeof requestToken !== "string" || !requestToken) throw new Error("CSRF token unavailable");

    const form = new FormData();
    form.append("file", file, fileName);
    form.append("medicalRecordNumber", mrn);
    form.append("reportType", reportType);
    if (confirmSyntheticCase && allowAiTransfer) {
        form.append("confirmSyntheticCase", "true");
        form.append("allowAiTransfer", "true");
        form.append("allowTextFallback", String(allowTextFallback === true));
    }
    return read(await fetch("/api/upload", { ...options, method: "POST", body: form,
        headers: { "X-REVIEWER-CSRF-TOKEN": requestToken }, signal: AbortSignal.timeout(45000) }));
}
