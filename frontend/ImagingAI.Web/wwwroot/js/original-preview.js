export async function createPreviewUrl(stream, mimeType, expectedLength) {
    const content = await stream.arrayBuffer();
    if (content.byteLength === 0 || (expectedLength !== null && content.byteLength !== expectedLength)) {
        throw new Error("Original preview stream was empty or incomplete.");
    }

    return URL.createObjectURL(new Blob([content], { type: mimeType }));
}

const pendingPreviews = new Map();

export async function fetchReviewerPreview(requestId, exceptionId) {
    const controller = new AbortController();
    pendingPreviews.set(requestId, controller);
    try {
        const response = await fetch(`/api/exceptions/${encodeURIComponent(exceptionId)}/original-file`, {
            method: "GET", credentials: "same-origin", mode: "same-origin", cache: "no-store",
            redirect: "error", signal: AbortSignal.any([controller.signal, AbortSignal.timeout(30000)])
        });
        if (response.status !== 200) return { status: response.status };
        const type = response.headers.get("content-type")?.split(";")[0];
        if (!["application/pdf", "image/png", "image/jpeg"].includes(type)) return { status: 415 };
        const length = response.headers.get("content-length");
        const expectedLength = length === null ? null : Number(length);
        if (expectedLength !== null && (expectedLength <= 0 || expectedLength > 20 * 1024 * 1024)) {
            return { status: 413 };
        }
        const url = await createPreviewUrl(response, type, expectedLength);
        if (controller.signal.aborted) {
            URL.revokeObjectURL(url);
            controller.signal.throwIfAborted();
        }
        return { status: 200, url, isPdf: type === "application/pdf" };
    } finally {
        pendingPreviews.delete(requestId);
    }
}

export function cancelReviewerPreview(requestId) {
    pendingPreviews.get(requestId)?.abort();
}
