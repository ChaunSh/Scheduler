// Fixed public fixture. No user data is sent and no Scheduler service is required.
function run(input) {
    const response = http.request({
        url: "https://raw.githubusercontent.com/ChaunSh/Scheduler/review-v23/apps/windows/PluginSamples/study/example.json",
        headers: { Accept: "application/json" }
    });
    if (!response.ok) {
        if (input.kind === "page") return { text: "HTTP " + response.status };
        throw new Error("Sample unavailable");
    }
    const periods = [["08:30", "09:50"], ["10:00", "11:20"]];
    const meetings = JSON.parse(response.body).map(row => ({
        code: row.id, title: row.name, days: row.day, room: row.place,
        start: periods[row.period - 1][0], end: periods[row.period - 1][1]
    }));
    if (input.kind === "import") return meetings;
    return {
        rows: meetings.map(m => ({
            label: m.code + " · " + m.title,
            value: m.days + " " + m.start + "–" + m.end + " · " + m.room
        }))
    };
}
