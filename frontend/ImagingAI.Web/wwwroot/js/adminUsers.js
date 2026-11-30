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
