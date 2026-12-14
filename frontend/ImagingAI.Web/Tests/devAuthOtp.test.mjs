import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";

const source = await readFile(new URL("../wwwroot/js/devAuth.js", import.meta.url), "utf8");
const api = await import("data:text/javascript;base64," + Buffer.from(source).toString("base64"));
const adminSource = await readFile(new URL("../wwwroot/js/adminUsers.js", import.meta.url), "utf8");
const adminApi = await import("data:text/javascript;base64," + Buffer.from(adminSource).toString("base64"));
const uploadSource = await readFile(new URL("../wwwroot/js/reviewerUpload.js", import.meta.url), "utf8");
const reviewerApi = await import("data:text/javascript;base64," + Buffer.from(uploadSource).toString("base64"));
const dashboardSource = await readFile(new URL("../wwwroot/js/reviewerDashboard.js", import.meta.url), "utf8");
const dashboardApi = await import("data:text/javascript;base64," + Buffer.from(dashboardSource).toString("base64"));
const previewSource = await readFile(new URL("../wwwroot/js/original-preview.js", import.meta.url), "utf8");
const previewApi = await import("data:text/javascript;base64," + Buffer.from(previewSource).toString("base64"));

test("large structured output returns a Blob with its status and intact manual review audit", async () => {
    const originalFetch = globalThis.fetch;
    const path = "/api/reviewer/structured-outputs/68";
    const json = JSON.stringify({
        reportId: 68,
        manualReview: {
            actorId: 7,
            summary: { originalAiText: "AI 摘要", adoptedText: "人工採用摘要", confirmed: true },
            items: Array.from({ length: 160 }, (_, index) => ({
                code: "fixture-warning", status: "manually_adopted",
                sources: [{ page: 1, blockId: `fixture-${index}`, text: "x".repeat(300) + "原文" }]
            }))
        }
    });
    try {
        globalThis.fetch = async (actualPath, options) => {
            assert.equal(actualPath, path);
            assert.equal(options.credentials, "same-origin");
            assert.equal(options.cache, "no-store");
            const response = new Response(json);
            response.text = () => assert.fail("structured output must not return a JSON string through interop");
            return response;
        };
        const payload = await dashboardApi.readStructuredStream("structured-fixture", path);
        assert.ok(payload instanceof Blob);
        assert.ok(payload.size > 32_768);
        assert.equal(await payload.slice(0, 3).text(), "200");
        assert.equal(await payload.slice(3).text(), json);

        globalThis.fetch = async () => new Response("private error body", { status: 403 });
        const denied = await dashboardApi.readStructuredStream("structured-denied", path);
        assert.equal(await denied.text(), "403");
    } finally {
        globalThis.fetch = originalFetch;
    }
});

test("reviewer correction requires fresh reviewer CSRF and preserves the request identity", async () => {
    const originalFetch = globalThis.fetch;
    const calls = [];
    let allow = false;
    globalThis.fetch = async (path, options) => {
        calls.push({ path, options });
        if (path === "/api/reviewer/csrf")
            return allow ? Response.json({ requestToken: "reviewer-fixture" }) : new Response(null, { status: 401 });
        return Response.json({ success: true });
    };
    const request = { requestId: "fixture-request", confirmedMrn: "00A7" };
    try {
        assert.equal((await dashboardApi.saveMrnCorrection("first", "7", request)).status, 401);
        assert.equal(calls.length, 1);
        allow = true;
        assert.equal((await dashboardApi.saveMrnCorrection("second", "7", request)).status, 200);
        assert.equal(calls[2].path, "/api/exceptions/7/resolve");
        assert.equal(calls[2].options.credentials, "same-origin");
        assert.equal(calls[2].options.method, "POST");
        assert.equal(calls[2].options.headers["X-REVIEWER-CSRF-TOKEN"], "reviewer-fixture");
        assert.deepEqual(JSON.parse(calls[2].options.body), request);
    } finally {
        globalThis.fetch = originalFetch;
    }
});

test("reviewer closure and revalidation use separate exact routes and fresh reviewer CSRF", async () => {
    const originalFetch = globalThis.fetch;
    const requests = [];
    globalThis.fetch = async (path, options) => {
        requests.push({ path, options });
        return path === "/api/reviewer/csrf"
            ? Response.json({ requestToken: `fixture-${requests.length}` })
            : Response.json({ success: true });
    };
    try {
        const closure = { note: "synthetic reason", expectedVersion: "7:10:11" };
        const revalidation = { requestId: "synthetic-request" };
        await dashboardApi.closeException("closure", "7", closure);
        await dashboardApi.revalidateMrn("revalidation", "7", revalidation);
        assert.deepEqual(requests.map(item => item.path), [
            "/api/reviewer/csrf", "/api/exceptions/7/unresolvable",
            "/api/reviewer/csrf", "/api/exceptions/7/revalidate"
        ]);
        for (const [request, body, token] of [
            [requests[1], closure, "fixture-1"], [requests[3], revalidation, "fixture-3"]
        ]) {
            assert.equal(request.options.method, "POST");
            assert.equal(request.options.mode, "same-origin");
            assert.equal(request.options.credentials, "same-origin");
            assert.equal(request.options.headers["X-REVIEWER-CSRF-TOKEN"], token);
            assert.deepEqual(JSON.parse(request.options.body), body);
        }
    } finally {
        globalThis.fetch = originalFetch;
    }
});

test("reviewer preview uses same-origin no-store transport and rejects unsupported content", async () => {
    const originalFetch = globalThis.fetch;
    const calls = [];
    let contentType = "text/html";
    globalThis.fetch = async (path, options) => {
        calls.push({ path, options });
        return new Response("%PDF-fixture", { headers: { "content-type": contentType } });
    };
    try {
        assert.deepEqual(await previewApi.fetchReviewerPreview("invalid", "7"), { status: 415 });
        contentType = "application/pdf";
        const result = await previewApi.fetchReviewerPreview("valid", "7");
        assert.equal(result.status, 200);
        assert.equal(result.isPdf, true);
        try { assert.equal(await (await originalFetch(result.url)).text(), "%PDF-fixture"); }
        finally { URL.revokeObjectURL(result.url); }
        assert.equal(calls[1].path, "/api/exceptions/7/original-file");
        assert.equal(calls[1].options.credentials, "same-origin");
        assert.equal(calls[1].options.cache, "no-store");
        assert.equal(calls[1].options.headers, undefined);
    } finally {
        globalThis.fetch = originalFetch;
    }
});

test("reviewer dashboard requests are same-origin and cancellation is scoped to the stale request", async () => {
    const originalFetch = globalThis.fetch;
    const calls = [];
    globalThis.fetch = (path, options) => {
        calls.push({ path, options });
        if (path.endsWith("/stats")) return Promise.resolve(Response.json({ pendingReview: 2 }));
        return new Promise((_, reject) => options.signal.addEventListener("abort", () => reject(options.signal.reason)));
    };
    try {
        const stale = dashboardApi.read("stale", "/api/dashboard/cases?search=%25_");
        const current = dashboardApi.read("current", "/api/dashboard/stats");
        dashboardApi.cancel("stale");
        await assert.rejects(stale, { name: "AbortError" });
        assert.equal((await current).status, 200);
        assert.equal(calls[0].options.credentials, "same-origin");
        assert.equal(calls[0].options.cache, "no-store");
        assert.equal(calls[1].options.signal.aborted, false);
    } finally {
        globalThis.fetch = originalFetch;
    }
});

test("formal review writes are restricted to exact methods and obtain fresh reviewer CSRF", async () => {
    const originalFetch = globalThis.fetch;
    const calls = [];
    globalThis.fetch = async (path, options) => {
        calls.push({ path, options });
        if (path === "/api/reviewer/csrf") return Response.json({ requestToken: "review-csrf" });
        return new Response(JSON.stringify({ succeeded: true, message: "saved" }), { status: 200 });
    };
    try {
        assert.equal((await dashboardApi.writeReview("invalid", "7", "submit", "PUT", {})).status, 400);
        assert.equal((await dashboardApi.writeReview("invalid-id", "7/8", "draft", "PUT", {})).status, 400);
        assert.equal(calls.length, 0);
        const request = { detail: { caseId: "7", version: 4, publicationVersion: "run.hash" } };
        const result = await dashboardApi.writeReview("valid", "7", "draft", "PUT", request);
        assert.equal(result.status, 200);
        assert.deepEqual(calls.map(call => call.path), ["/api/reviewer/csrf", "/api/ocr/reviews/7/draft"]);
        assert.equal(calls[1].options.method, "PUT");
        assert.equal(calls[1].options.mode, "same-origin");
        assert.equal(calls[1].options.credentials, "same-origin");
        assert.equal(calls[1].options.cache, "no-store");
        assert.equal(calls[1].options.headers["X-REVIEWER-CSRF-TOKEN"], "review-csrf");
        assert.deepEqual(JSON.parse(calls[1].options.body), request);
    } finally {
        globalThis.fetch = originalFetch;
    }
});

test("reviewer upload stops on failed CSRF and submits only authorized multipart fields", async () => {
    const originalFetch = globalThis.fetch;
    const requests = [];
    let allow = false;
    globalThis.fetch = async (path, options) => {
        requests.push({ path, options });
        if (path === "/api/reviewer/csrf")
            return allow ? Response.json({ requestToken: "fixture" }) : new Response(null, { status: 401 });
        return Response.json({ caseId: "7" }, { status: 202 });
    };
    const file = new Blob(["%PDF-fixture"]);
    try {
        assert.equal((await reviewerApi.upload(file, "fixture.pdf", "00A7", "自動辨識")).status, 401);
        assert.equal(requests.length, 1);
        allow = true;
        assert.equal((await reviewerApi.upload(file, "fixture.pdf", "00A7", "自動辨識")).status, 202);
        assert.deepEqual(requests.map(request => request.path), ["/api/reviewer/csrf", "/api/reviewer/csrf", "/api/upload"]);
        const { options } = requests[2];
        assert.equal(options.credentials, "same-origin");
        assert.equal(options.mode, "same-origin");
        assert.equal(options.method, "POST");
        assert.equal(options.headers["X-REVIEWER-CSRF-TOKEN"], "fixture");
        assert.deepEqual([...options.body.keys()], ["file", "medicalRecordNumber", "reportType"]);
        assert.equal(options.body.get("medicalRecordNumber"), "00A7");
        assert.equal(await options.body.get("file").text(), "%PDF-fixture");
        await reviewerApi.upload(file, "fixture.pdf", "00A7", "自動辨識", true, false, true);
        assert.deepEqual([...requests.at(-1).options.body.keys()], ["file", "medicalRecordNumber", "reportType"]);
        await reviewerApi.upload(file, "fixture.pdf", "00A7", "自動辨識", true, true, true);
        const optedIn = requests.at(-1).options.body;
        assert.deepEqual([...optedIn.keys()], [
            "file", "medicalRecordNumber", "reportType", "confirmSyntheticCase", "allowAiTransfer", "allowTextFallback"
        ]);
        assert.equal(optedIn.get("confirmSyntheticCase"), "true");
        assert.equal(optedIn.get("allowAiTransfer"), "true");
        assert.equal(optedIn.get("allowTextFallback"), "true");
    } finally {
        globalThis.fetch = originalFetch;
    }
});

test("admin security write needs OTP success and preserves If-Match on both requests", async () => {
    const code = { value: "012345" };
    const originalDocument = globalThis.document;
    const originalFetch = globalThis.fetch;
    const requests = [];
    let verificationStatus = 403;
    globalThis.document = { getElementById: () => code };
    globalThis.fetch = async (path, options) => {
        if (path.endsWith("/csrf")) return Response.json({ token: "fixture" });
        requests.push({ path, options });
        return new Response(null, { status: path.endsWith("/step-up") ? verificationStatus : 204 });
    };
    try {
        const change = { operation: "USER_RESET_MFA" };
        assert.equal((await adminApi.changeSecurity("7", change, '"fixture"', true)).status, 403);
        assert.equal(code.value, "");
        assert.equal(requests.length, 1);
        code.value = "012345";
        verificationStatus = 204;
        assert.equal((await adminApi.changeSecurity("7", change, '"fixture"', true)).status, 204);
        assert.equal(requests[1].options.headers["If-Match"], '"fixture"');
        assert.deepEqual(JSON.parse(requests[1].options.body), { change, code: "012345" });
        assert.equal(requests[2].path, "/api/admin/users/7/security");
        assert.equal(requests[2].options.method, "PUT");
        assert.equal(requests[2].options.headers["If-Match"], '"fixture"');
        assert.deepEqual(JSON.parse(requests[2].options.body), change);
    } finally {
        globalThis.document = originalDocument;
        globalThis.fetch = originalFetch;
    }
});

class Form {
    constructor(code) {
        this.fields = Array.from(code, value => ({ value }));
    }
    querySelectorAll() { return this.fields; }
}
globalThis.HTMLFormElement = Form;

test("OTP keeps leading zeros, clears input, and uses fresh CSRF", async () => {
    const form = new Form("012345");
    const requests = [];
    globalThis.fetch = async (path, options) => {
        requests.push({ path, options });
        assert.ok(form.fields.every(field => field.value === ""));
        if (path.endsWith("/csrf")) return Response.json({ requestToken: "phase-specific" });
        return Response.json({ state: "roleSelectionRequired", availableRoleCodes: ["MEDICAL_REVIEWER", "SYSTEM_ADMIN"],
            expiresInSeconds: 120, otp: "012345", email: "synthetic@example.invalid" });
    };
    const result = await api.verifyOtp(form);
    assert.equal(result.status, 200);
    assert.equal(result.json.state, "roleSelectionRequired");
    assert.equal(result.json.otp, undefined);
    assert.equal(result.json.email, undefined);
    assert.deepEqual(requests.map(r => r.path), ["/api/auth/csrf", "/api/auth/otp/verify"]);
    assert.equal(requests[1].options.headers["X-CSRF-TOKEN"], "phase-specific");
    assert.deepEqual(JSON.parse(requests[1].options.body), { code: "012345" });
});

test("incomplete and non-ASCII OTPs never reach the network", async () => {
    globalThis.fetch = () => assert.fail("network called for invalid input");
    for (const code of ["01234", "０12345", "0123456"]) {
        const form = new Form(code);
        assert.equal((await api.verifyOtp(form)).status, 400);
        assert.ok(form.fields.every(field => field.value === ""));
    }
});

test("resend clears stale input, has no payload, honors server retry header and does not retry", async () => {
    const form = new Form("123456");
    const paths = [];
    globalThis.fetch = async (path, options) => {
        paths.push(path);
        if (path.endsWith("/csrf")) return Response.json({ requestToken: "otp" });
        assert.equal(options.body, undefined);
        return Response.json({ code: "rate_limited" }, { status: 429, headers: { "Retry-After": "42" } });
    };
    const result = await api.resendOtp(form);
    assert.equal(result.status, 429);
    assert.equal(result.retryAfter, "42");
    assert.deepEqual(paths, ["/api/auth/csrf", "/api/auth/otp/resend"]);
    assert.ok(form.fields.every(field => field.value === ""));
});

test("a second submit or resend cannot share the in-flight form", async () => {
    const form = new Form("123456");
    let release;
    globalThis.fetch = () => new Promise(resolve => { release = resolve; });
    const first = api.verifyOtp(form);
    assert.equal((await api.verifyOtp(form)).transportError, "protocol_error");
    assert.equal((await api.resendOtp(form)).transportError, "protocol_error");
    release(Response.json({ code: "verification_unavailable" }, { status: 503 }));
    assert.equal((await first).duringCsrf, true);
});

test("recovery does not cancel a session established in another tab", async () => {
    const requests = [];
    globalThis.fetch = async (path, options) => {
        requests.push({ path, options });
        if (path.endsWith("/csrf")) return Response.json({ requestToken: "previous-phase" });
        if (path.endsWith("/me")) return Response.json({ code: "invalid_session" }, { status: 401 });
        return Response.json({ code: "invalid_csrf" }, { status: 400 });
    };
    assert.equal((await api.recoverLogin()).status, 400);
    assert.deepEqual(requests.map(r => r.path), ["/api/auth/csrf", "/api/auth/me", "/api/auth/logout"]);
    assert.equal(requests[2].options.headers["X-CSRF-TOKEN"], "previous-phase");
});
