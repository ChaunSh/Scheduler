// Developer template. Replace .example with official URLs and adapt the public API contract.
// Never ask users to paste cookies, tokens or passwords into fields or plugin settings.
function run(input) {
    const result = session.request({
        url: "https://portal.campus.example/api/timetable",
        headers: { Accept: "application/json" }
    });
    if (result.status === 401 || result.status === 403) {
        session.logout();
        throw new Error("Sign-in required");
    }
    if (!result.ok) throw new Error("Timetable unavailable");
    return JSON.parse(result.body).map(item => ({
        code: item.code, title: item.title, days: item.days,
        start: item.start, end: item.end, room: item.room || ""
    }));
}
