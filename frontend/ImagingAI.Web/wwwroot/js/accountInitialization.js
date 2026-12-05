export function attach(root) {
    const start = root.querySelector("[data-init-start]");
    const verify = root.querySelector("[data-init-verify]");
    const complete = root.querySelector("[data-init-complete]");
    const status = root.querySelector("[data-init-status]");
    const buttons = [...root.querySelectorAll("button")];
    const prefix = "/api/account-initialization/";
    let busy = false;
    let locked = false;

    async function send(path, body) {
        const options = { credentials: "same-origin", cache: "no-store", redirect: "error" };
        const csrf = await fetch(prefix + "csrf", { ...options, signal: AbortSignal.timeout(10000) });
        if (!csrf.ok) return csrf;
        const { token } = await csrf.json();
        return fetch(prefix + path, {
            ...options, method: "POST", signal: AbortSignal.timeout(15000),
            headers: { "Content-Type": "application/json", "X-INITIALIZATION-CSRF-TOKEN": token },
            body: JSON.stringify(body)
        });
    }

    function handle(form, action) {
        form.addEventListener("submit", async event => {
            event.preventDefault();
            if (busy || locked) return;
            busy = true;
            buttons.forEach(button => button.disabled = true);
            try { await action(new FormData(form)); }
            catch {
                if (form === complete) locked = true;
                status.textContent = "未能確認操作結果。若已送出密碼設定，請先聯絡管理員核對。";
            }
            finally { busy = false; buttons.forEach(button => button.disabled = locked); }
        });
    }
    handle(start, async data => {
        verify.hidden = true;
        complete.hidden = true;
        verify.reset();
        complete.reset();
        const response = await send("challenge", { username: data.get("username"), email: data.get("email") });
        if (response.status === 202) {
            verify.hidden = false;
            status.textContent = "若資料符合初始化條件，系統會寄送驗證碼。";
        } else status.textContent = "目前無法送出驗證請求，請稍後再試。";
    });
    handle(verify, async data => {
        const code = data.get("code");
        verify.reset();
        const response = await send("verify", { code });
        if (response.status === 204) {
            verify.hidden = true;
            complete.hidden = false;
            status.textContent = "Email 驗證通過，請設定初始密碼。";
        } else if (response.status === 200 && (await response.json()).purpose === "emailReverify") {
            locked = true;
            const confirmed = await send("complete", { password: null });
            if (confirmed.status === 204) {
                start.hidden = verify.hidden = true;
                status.textContent = "Email 重新驗證已完成。若帳號已停用，請聯絡管理員。";
            } else {
                locked = confirmed.status === 503;
                const id = confirmed.headers.get("X-Operation-Id");
                status.textContent = locked
                    ? "未能確認驗證結果，請聯絡管理員核對。" + (id ? " 操作編號：" + id : "")
                    : "驗證已失效，請重新寄送及驗證。";
            }
        } else status.textContent = "無法驗證。請確認驗證碼或重新寄送。";
    });
    handle(complete, async data => {
        const password = data.get("password");
        complete.reset();
        if (password !== data.get("confirmation")) {
            status.textContent = "兩次輸入的密碼不相同。";
            return;
        }
        const response = await send("complete", { password });
        if (response.status === 204) {
            locked = true;
            start.hidden = complete.hidden = true;
            status.textContent = "Email 與初始密碼設定已完成。請等待管理員啟用帳號。";
        } else if (response.status === 503) {
            locked = true;
            const id = response.headers.get("X-Operation-Id");
            status.textContent = "未能確認設定結果，請聯絡管理員核對。" + (id ? " 操作編號：" + id : "");
        } else status.textContent = response.status === 400 ? "請設定 15～256 字元的有效密碼。" : "驗證已失效，請重新寄送及驗證。";
    });
    start.querySelector("button").disabled = false;
}
