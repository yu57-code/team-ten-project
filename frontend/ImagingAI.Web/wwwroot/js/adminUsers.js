async function read(path) {
    try {
        const response = await fetch(path, {
            method: "GET",
            credentials: "same-origin",
            cache: "no-store",
            redirect: "error",
            signal: AbortSignal.timeout(10000)
        });
        if (response.status !== 200)
            return { status: response.status };
        if (!response.headers.get("Content-Type")?.startsWith("application/json"))
            return { status: 0 };
        return { status: 200, body: await response.text(), eTag: response.headers.get("ETag") };
    } catch {
        return { status: 0 };
    }
}

export function listUsers(search, role, active, page, pageSize) {
    const query = new URLSearchParams({ page, pageSize });
    if (search) query.set("search", search);
    if (role) query.set("roleCode", role);
    if (active !== null) query.set("isActive", String(active));
    return read("/api/admin/users?" + query);
}

export function getUser(id) {
    if (typeof id !== "string" || !/^[1-9][0-9]{0,18}$/.test(id))
        return Promise.resolve({ status: 400 });
    return read("/api/admin/users/" + id);
}

export function listRoles() {
    return read("/api/admin/roles");
}

async function adminWrite(path, method, body, etag) {
    try {
        const options = { credentials: "same-origin", cache: "no-store", redirect: "error" };
        const csrf = await fetch("/api/admin/csrf", { ...options, signal: AbortSignal.timeout(10000) });
        if (!csrf.ok) return { status: csrf.status };
        const { token } = await csrf.json();
        if (typeof token !== "string") return { status: 0 };
        const headers = { "Content-Type": "application/json", "X-ADMIN-CSRF-TOKEN": token };
        if (etag) headers["If-Match"] = etag;
        const response = await fetch(path, { ...options, method, headers, body: JSON.stringify(body),
            signal: AbortSignal.timeout(20000) });
        const problem = response.status === 403 ? await response.json().catch(() => null) : null;
        return { status: response.status, operationId: response.headers.get("X-Operation-Id"),
            code: typeof problem?.code === "string" ? problem.code : null,
            location: response.status === 201 ? response.headers.get("Location") : null };
    } catch {
        return { status: 0 };
    }
}

function takeInput(id) {
    const input = document.getElementById(id);
    const value = input?.value ?? "";
    if (input) input.value = "";
    return value;
}

export function beginCreate(user) {
    return beginStepUp("/api/admin/users/create-step-up", { user });
}

function beginStepUp(path, intent, etag) {
    const password = takeInput("admin-create-password");
    if (!password.trim()) return Promise.resolve({ status: 400, code: "step_up_password_required" });
    return adminWrite(path, "POST", { ...intent, password }, etag);
}

export async function verifyAndCreate(user) {
    const verify = await verifyStepUp("/api/admin/users/create-step-up/verify", { user });
    if (verify.status !== 204) return verify;
    return adminWrite("/api/admin/users", "POST", user);
}

function verifyStepUp(path, intent, etag) {
    const code = takeInput("admin-create-otp");
    if (!/^[0-9]{6}$/.test(code)) return Promise.resolve({ status: 400, code: "step_up_code_required" });
    return adminWrite(path, "POST", { ...intent, code }, etag);
}

export function cancelCreate() {
    takeInput("admin-create-password");
    takeInput("admin-create-otp");
    return adminWrite("/api/admin/users/create-step-up", "POST", { cancel: true });
}

export function renameUser(id, displayName, etag) {
    if (typeof id !== "string" || !/^[1-9][0-9]{0,18}$/.test(id) || typeof etag !== "string")
        return Promise.resolve({ status: 400 });
    return adminWrite("/api/admin/users/" + id, "PUT", { displayName }, etag);
}

export async function changeSecurity(id, change, etag, verify) {
    if (typeof id !== "string" || !/^[1-9][0-9]{0,18}$/.test(id) || typeof etag !== "string")
        return { status: 400 };
    const path = "/api/admin/users/" + id;
    if (!verify) return beginStepUp(path + "/step-up", { change }, etag);
    const result = await verifyStepUp(path + "/step-up", { change }, etag);
    return result.status === 204 ? adminWrite(path + "/security", "PUT", change, etag) : result;
}

export function cancelSecurity(id) {
    takeInput("admin-create-password");
    takeInput("admin-create-otp");
    if (typeof id !== "string" || !/^[1-9][0-9]{0,18}$/.test(id))
        return Promise.resolve({ status: 400 });
    return adminWrite("/api/admin/users/" + id + "/step-up", "POST", { cancel: true });
}
