const requests = new Map();

export function read(id, path) {
    return readResponse(id, path, async response => ({
        status: response.status, body: await response.text()
    }));
}

export function readStructuredStream(id, path) {
    // Three ASCII status bytes precede the UTF-8 body. The Blob travels as a JS stream reference.
    return readResponse(id, path, async response => new Blob([
        String(response.status),
        response.ok ? await response.blob() : ""
    ]));
}

async function readResponse(id, path, consume) {
    const controller = new AbortController();
    requests.set(id, controller);
    try {
        const response = await fetch(path, {
            credentials: "same-origin", mode: "same-origin", cache: "no-store", redirect: "error",
            signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)])
        });
        return await consume(response);
    } finally {
        requests.delete(id);
    }
}

export async function writeReview(id, caseId, action, method, request) {
    const routes = {
        draft: ["PUT", "draft"],
        submit: ["POST", "submit"],
        return: ["POST", "return"]
    };
    const route = routes[action];
    if (!route || method !== route[0] || !/^\d+$/.test(String(caseId)))
        return { status: 400, body: "" };
    const controller = new AbortController();
    requests.set(id, controller);
    const options = {
        credentials: "same-origin", mode: "same-origin", cache: "no-store", redirect: "error",
        signal: AbortSignal.any([controller.signal, AbortSignal.timeout(30000)])
    };
    const diagnostic = action === "draft" || action === "submit";
    const trace = (stage, status, requestTraceId) => {
        if (diagnostic) console.info("[ReviewDiag]", { action, id, stage, status, requestTraceId });
    };
    let stage = "csrf-fetch";
    try {
        const csrf = await fetch("/api/reviewer/csrf", options);
        trace("csrf-response", csrf.status);
        if (!csrf.ok) return { status: csrf.status, body: "" };
        stage = "csrf-json";
        const payload = await csrf.json();
        if (typeof payload.requestToken !== "string" || !payload.requestToken) {
            trace("csrf-token-missing");
            return { status: 403, body: "" };
        }
        trace("csrf-ready");
        stage = "request-json";
        const body = JSON.stringify(request);
        stage = "write-fetch";
        trace(stage);
        const response = await fetch(`/api/ocr/reviews/${encodeURIComponent(caseId)}/${route[1]}`, {
            ...options, method,
            headers: { "Content-Type": "application/json", "X-REVIEWER-CSRF-TOKEN": payload.requestToken,
                ...(diagnostic && /^[a-f0-9]{32}$/.test(id) ? { "X-Review-Diagnostic-Id": id } : {}) },
            body
        });
        trace("write-response", response.status, response.headers.get("X-Review-Trace-Id"));
        stage = "response-body";
        return { status: response.status, body: await response.text() };
    } catch (error) {
        trace(stage + "-failed");
        throw error;
    } finally {
        requests.delete(id);
    }
}

export function cancel(id) {
    requests.get(id)?.abort();
}

export function saveMrnCorrection(id, exceptionId, request) {
    return writeException(id, exceptionId, "resolve", request);
}

export function revalidateMrn(id, exceptionId, request) {
    return writeException(id, exceptionId, "revalidate", request);
}

export function closeException(id, exceptionId, request) {
    return writeException(id, exceptionId, "unresolvable", request);
}

async function writeException(id, exceptionId, action, request) {
    const controller = new AbortController();
    requests.set(id, controller);
    const options = {
        credentials: "same-origin", mode: "same-origin", cache: "no-store", redirect: "error",
        signal: AbortSignal.any([controller.signal, AbortSignal.timeout(30000)])
    };
    try {
        const csrf = await fetch("/api/reviewer/csrf", options);
        if (!csrf.ok) return { status: csrf.status, body: "" };
        const { requestToken } = await csrf.json();
        if (typeof requestToken !== "string" || !requestToken) throw new Error("CSRF token unavailable");
        const response = await fetch(`/api/exceptions/${encodeURIComponent(exceptionId)}/${action}`, {
            ...options, method: "POST",
            headers: { "Content-Type": "application/json", "X-REVIEWER-CSRF-TOKEN": requestToken },
            body: JSON.stringify(request)
        });
        return { status: response.status, body: await response.text() };
    } finally {
        requests.delete(id);
    }
}
