// Scheduler plugin API v1. Only inputs explicitly provided by the host are available.
function run(input) {
    const options = input.settings;
    if (input.kind === "import") {
        const periods = [["08:30", "09:50"], ["10:00", "11:20"], ["14:00", "15:20"]];
        return JSON.parse(input.text).map(row => {
            const times = periods[row.period - 1];
            return {
                code: row.id, title: row.name, days: row.day, start: times[0], end: times[1],
                room: options.campus + row.place
            };
        });
    }
    const zh = input.locale === "zh-CN";
    const time = Number(input.fields.minutes);
    const rest = Number(options.breakTime);
    const length = Number(options.length);
    if (time < 0 || rest < 0 || !Number.isInteger(time) || !Number.isInteger(rest)) {
        return {text: zh ? "请填写非负整数。" : "Use nonnegative whole minutes."};
    }
    const count = Math.floor((time + rest) / (length + rest));
    const rows = [
        {label: zh ? "自习段数" : "Study blocks", value: String(count)},
        {label: zh ? "学习分钟数" : "Minutes of study", value: String(count * length)}
    ];
    if (options.details === "true") rows.push({
        label: zh ? "剩余分钟数" : "Unused minutes",
        value: String(time - count * length - Math.max(0, count - 1) * rest)
    });
    return {text: input.fields.focus.trim() || (zh ? "今日自习" : "Today’s study"), rows};
}
