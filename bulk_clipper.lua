function descriptor()
    return {
        title = "Bulk Clipper",
        version = "1.0.0",
        author = "Sid110307",
        shortdesc = "Bulk Clipper",
        description = "VLC plugin to mark many in/out points of a video and export them in one batch",
        capabilities = {"input-listener"}
    }
end

local dlg = nil
local clip_list = nil
local status_label = nil
local output_input = nil
local accurate_check = nil
local overwrite_check = nil
local concurrency_input = nil
local vbitrate_input = nil
local abitrate_input = nil

local clips = {}
local mark_in = nil
local mark_uri = nil
local mark_name = nil

local vlm = nil
local export_state = nil

local sep = nil
local is_windows = false

local function init_platform()
    sep = package.config:sub(1, 1)
    is_windows = (sep == "\\")
end

local reserved_names = {
    CON = true, PRN = true, AUX = true, NUL = true,
    COM1 = true, COM2 = true, COM3 = true, COM4 = true, COM5 = true,
    COM6 = true, COM7 = true, COM8 = true, COM9 = true,
    LPT1 = true, LPT2 = true, LPT3 = true, LPT4 = true, LPT5 = true,
    LPT6 = true, LPT7 = true, LPT8 = true, LPT9 = true
}

local function current_item()
    if vlc.player and vlc.player.item then
        return vlc.player.item()
    end
    if vlc.input and vlc.input.item then
        return vlc.input.item()
    end
    return nil
end

local function current_time_seconds()
    if vlc.player and vlc.player.get_time then
        local us = vlc.player.get_time()
        if us then return us / 1000000 end
    end
    if vlc.object and vlc.object.input then
        local input = vlc.object.input()
        if input then
            local us = vlc.var.get(input, "time")
            if us then return us / 1000000 end
        end
    end
    return nil
end

local function set_status(text)
    if status_label then status_label:set_text(text) end
    vlc.msg.info("[Bulk Clipper] " .. text)
end

local function fmt_time(sec)
    if not sec then return "--:--:--.---" end
    if sec < 0 then sec = 0 end
    local h = math.floor(sec / 3600)
    local m = math.floor((sec % 3600) / 60)
    local s = sec % 60
    return string.format("%02d:%02d:%06.3f", h, m, s)
end

local function clamp(n, lo, hi)
    if n < lo then return lo end
    if n > hi then return hi end
    return n
end

local function sanitize_name(name)
    name = name or "video"
    name = name:gsub("[\\/:*?\"<>|]", "_")
    name = name:gsub("[%c]", "_")
    name = name:gsub("^%s+", ""):gsub("%s+$", "")
    name = name:gsub("[%.%s]+$", "")
    if name == "" then name = "video" end
    if reserved_names[name:upper()] then name = name .. "_" end
    return name
end

local function normalize_vlc_path(path)
    if is_windows then
        path = path:gsub("\\", "/")
    end
    return path
end

local function vlm_quote(value)
    value = tostring(value or "")
    value = value:gsub('"', '\\"')
    return '"' .. value .. '"'
end

local function ensure_dir(path)
    if not path or path == "" then return false, "Output folder is empty" end

    local normalized = path:gsub("\\", "/")
    local drive, remainder = normalized:match("^(%a:)/(.*)$")
    local unix_root = false

    if not drive then
        if normalized:sub(1, 1) == "/" then
            unix_root = true
            remainder = normalized:sub(2)
        else
            remainder = normalized
        end
    end

    local current = ""
    local first = true

    for part in remainder:gmatch("[^/]+") do
        if first and drive then
            current = drive .. "/" .. part
        elseif first and unix_root then
            current = "/" .. part
        elseif first then
            current = part
        else
            current = current .. "/" .. part
        end
        first = false

        local res, err = vlc.io.mkdir(current, "0755")
        if res ~= 0 and err ~= vlc.errno.EEXIST then
            return false, "Could not create output folder: " .. current
        end
    end

    return true
end

local function file_size(path)
    local f = vlc.io.open(path, "r")
    if not f then return nil end
    local size = f:seek("end")
    f:close()
    return size
end

local function unique_output_path(path)
    local f = vlc.io.open(path, "r")
    if not f then return path end
    f:close()

    local stem, ext = path:match("^(.*)(%.[^%.\\/]+)$")
    stem = stem or path
    ext = ext or ""

    local n = 1
    while true do
        local candidate = string.format("%s(%d)%s", stem, n, ext)
        local cf = vlc.io.open(candidate, "r")
        if not cf then return candidate end
        cf:close()
        n = n + 1
    end
end

local function build_output_path(folder, clip, index)
    local safe = sanitize_name(clip.name)
    local stem = safe:match("^(.*)%.[^%.]+$") or safe
    local filename = string.format("%s_clip_%03d.mkv", stem, index)
    return folder .. sep .. filename
end

local function get_concurrency_limit(total)
    local raw = concurrency_input and concurrency_input:get_text() or ""
    local n = tonumber(raw)

    -- take between 1 and min(8, total) else 2
    if not n then n = 2 end
    n = math.floor(n + 0.5)
    if n < 1 then n = 1 end
    return clamp(n, 1, math.max(1, math.min(8, total)))
end

local function run_vlm(command)
    vlc.msg.info("[Bulk Clipper] VLM: " .. command)
    local result = vlm:execute_command(command)
    if result and result.value and result.value ~= "" then
        vlc.msg.info("[Bulk Clipper] VLM result: " .. tostring(result.value))
    end
    return result
end

local function rebuild_list()
    if not clip_list then return end
    clip_list:clear()
    for i, c in ipairs(clips) do
        local label
        if export_state and export_state.jobs[i] then
            label = string.format("%03d  %s -> %s   (%s)  [%s]",
                i, fmt_time(c.start_time), fmt_time(c.end_time),
                c.name or "video", export_state.jobs[i].state)
        else
            label = string.format("%03d  %s -> %s   (%s)",
                i, fmt_time(c.start_time), fmt_time(c.end_time), c.name or "video")
        end
        clip_list:add_value(label, i)
    end
end

local function maybe_refresh()
    if export_state then refresh_status() end
end

function input_changed()
    if mark_in and mark_uri then
        local item = current_item()
        local new_uri = item and item:uri() or nil
        if new_uri ~= mark_uri then
            mark_in = nil
            mark_uri = nil
            mark_name = nil
            set_status("Playback changed - IN marker cleared.")
        end
    end
    maybe_refresh()
end

function mark_in_point()
    maybe_refresh()
    local item = current_item()
    local t = current_time_seconds()
    if not item or not t then
        set_status("No active video.")
        return
    end

    mark_in = t
    mark_uri = item:uri()
    mark_name = item:name() or "video"
    set_status("IN marked at " .. fmt_time(mark_in))
end

function mark_out_and_add()
    maybe_refresh()
    if not mark_in then
        set_status("Mark IN first.")
        return
    end

    local item = current_item()
    local t = current_time_seconds()
    if not item or not t then
        set_status("No active video.")
        return
    end

    local uri = item:uri()
    if uri ~= mark_uri then
        set_status("The video changed after Mark IN. Mark IN again on this video.")
        return
    end
    if t <= mark_in then
        set_status("OUT must be after IN.")
        return
    end

    table.insert(clips, {
        uri = mark_uri,
        name = mark_name,
        start_time = mark_in,
        end_time = t
    })

    local n = #clips
    set_status(string.format("Added clip %d: %s -> %s", n, fmt_time(mark_in), fmt_time(t)))
    mark_in = nil
    mark_uri = nil
    mark_name = nil
    rebuild_list()
end

function delete_selected()
    if export_state then
        set_status("Export in progress. Wait for it to finish before editing the queue.")
        return
    end
    if not clip_list then return end
    local selected = clip_list:get_selection()
    if not selected or next(selected) == nil then
        set_status("Select one or more queued clips first.")
        return
    end

    local ids = {}
    for id, _ in pairs(selected) do table.insert(ids, tonumber(id)) end
    table.sort(ids, function(a, b) return a > b end)
    for _, id in ipairs(ids) do
        if id and clips[id] then table.remove(clips, id) end
    end
    rebuild_list()
    set_status("Deleted selected clip(s).")
end

function clear_all()
    if export_state then
        set_status("Export in progress. Wait for it to finish before clearing the queue.")
        return
    end
    clips = {}
    mark_in = nil
    mark_uri = nil
    mark_name = nil
    rebuild_list()
    set_status("Queue cleared.")
end

local function start_job(job)
    local dst = vlm_quote(job.output_path)
    local sout

    if job.accurate then
        sout = string.format(
            "#transcode{vcodec=h264,acodec=mp4a,vb=%d,ab=%d}:std{access=file,mux=mkv,dst=%s}",
            job.vbitrate, job.abitrate, dst)
    else
        sout = string.format("#std{access=file,mux=mkv,dst=%s}", dst)
    end

    run_vlm("new " .. job.job_name .. " broadcast enabled")
    run_vlm("setup " .. job.job_name .. " input " .. vlm_quote(job.clip.uri))
    run_vlm(string.format("setup %s option start-time=%.6f", job.job_name, job.clip.start_time))
    run_vlm(string.format("setup %s option run-time=%.6f", job.job_name,
        job.clip.end_time - job.clip.start_time))
    run_vlm("setup " .. job.job_name .. " output " .. sout)
    run_vlm("control " .. job.job_name .. " play")

    job.state = "Exporting"
    job.poll_count = 0
    job.stable_ticks = 0
    job.last_size = nil
end

function refresh_status()
    if not export_state then
        set_status("No export in progress.")
        return
    end

    local state = export_state
    local changed = false

    for _, job in ipairs(state.jobs) do
        if job.state == "Exporting" then
            run_vlm("show " .. job.job_name)
            job.poll_count = job.poll_count + 1

            local size = file_size(job.output_path)
            if size and size > 0 and size == job.last_size then
                job.stable_ticks = job.stable_ticks + 1
            else
                job.stable_ticks = 0
            end
            job.last_size = size

            if job.stable_ticks >= 2 and size and size > 0 then
                job.state = "Done"
                run_vlm("control " .. job.job_name .. " stop")
                run_vlm("del " .. job.job_name)
                state.active = state.active - 1
                state.completed = state.completed + 1
                changed = true
            elseif job.poll_count >= 20 and (not size or size == 0) then
                job.state = "Failed"
                run_vlm("control " .. job.job_name .. " stop")
                run_vlm("del " .. job.job_name)
                state.active = state.active - 1
                state.completed = state.completed + 1
                changed = true
            end
        end
    end

    while state.active < state.concurrency and state.next_index <= #state.jobs do
        local job = state.jobs[state.next_index]
        state.next_index = state.next_index + 1
        if job.state == "Queued" then
            start_job(job)
            state.active = state.active + 1
            changed = true
        end
    end

    if changed then rebuild_list() end

    if state.completed >= state.total then
        local failed = 0
        for _, j in ipairs(state.jobs) do
            if j.state == "Failed" then failed = failed + 1 end
        end
        if failed == 0 then
            set_status(string.format("Done. Exported %d clip(s) to %s", state.total, state.folder))
        else
            set_status(string.format("Finished with %d failure(s). Check VLC Messages.", failed))
        end
        export_state = nil
    else
        set_status(string.format("Exporting: %d done, %d active, %d queued. Use Refresh Status to update.",
            state.completed, state.active, state.total - state.completed - state.active))
    end
end

function export_all()
    if #clips == 0 then
        set_status("Queue is empty.")
        return
    end
    if export_state then
        set_status("An export is already running. Use Refresh Status.")
        return
    end

    local folder = output_input and output_input:get_text() or ""
    local accurate = accurate_check and accurate_check:get_checked() or false
    local overwrite = overwrite_check and overwrite_check:get_checked() or false

    local ok, err = ensure_dir(folder)
    if not ok then
        set_status(err)
        return
    end

    if not vlm then vlm = vlc.vlm() end

    local vbitrate = tonumber(vbitrate_input and vbitrate_input:get_text() or "") or 4000
    local abitrate = tonumber(abitrate_input and abitrate_input:get_text() or "") or 192
    vbitrate = clamp(math.floor(vbitrate), 100, 50000)
    abitrate = clamp(math.floor(abitrate), 32, 512)

    local batch_id = tostring(os.time())
    local jobs = {}

    for i, clip in ipairs(clips) do
        local output_path = normalize_vlc_path(build_output_path(folder, clip, i))
        if not overwrite then
            output_path = unique_output_path(output_path)
        end

        table.insert(jobs, {
            clip = clip,
            job_name = string.format("bulkclip_%s_%03d", batch_id, i),
            output_path = output_path,
            accurate = accurate,
            vbitrate = vbitrate,
            abitrate = abitrate,
            state = "Queued",
            poll_count = 0,
            stable_ticks = 0,
            last_size = nil
        })
    end

    export_state = {
        jobs = jobs,
        total = #jobs,
        completed = 0,
        active = 0,
        next_index = 1,
        concurrency = get_concurrency_limit(#jobs),
        folder = folder
    }

    set_status(string.format("Starting export: %d clip(s), up to %d concurrent...",
        #jobs, export_state.concurrency))
    rebuild_list()
    refresh_status()
end

function activate()
    init_platform()
    dlg = vlc.dialog("Bulk Clipper")

    dlg:add_label("1. Play a video and mark a range:", 1, 1, 4, 1)
    dlg:add_button("Mark IN", mark_in_point, 1, 2, 1, 1)
    dlg:add_button("Mark OUT + Add", mark_out_and_add, 2, 2, 2, 1)
    dlg:add_button("Delete selected", delete_selected, 4, 2, 1, 1)

    clip_list = dlg:add_list(1, 3, 4, 4)

    dlg:add_label("Output folder:", 1, 7, 1, 1)
    output_input = dlg:add_text_input(vlc.config.homedir() .. sep .. "VLC-Clips", 2, 7, 3, 1)

    accurate_check = dlg:add_check_box("Accurate mode (slower)", false, 1, 8, 4, 1)

    dlg:add_label("Advanced options:", 1, 9, 4, 1)
    dlg:add_label("Max concurrent exports:", 1, 10, 2, 1)
    concurrency_input = dlg:add_text_input("2", 3, 10, 2, 1)

    overwrite_check = dlg:add_check_box("Overwrite existing files (default: auto-numbered copies)", false, 1, 11, 4, 1)

    dlg:add_label("Accurate video bitrate (kbps):", 1, 12, 2, 1)
    vbitrate_input = dlg:add_text_input("4000", 3, 12, 2, 1)

    dlg:add_label("Accurate audio bitrate (kbps):", 1, 13, 2, 1)
    abitrate_input = dlg:add_text_input("192", 3, 13, 2, 1)

    dlg:add_button("Export All", export_all, 1, 14, 1, 1)
    dlg:add_button("Refresh Status", refresh_status, 2, 14, 1, 1)
    dlg:add_button("Clear Queue", clear_all, 3, 14, 1, 1)
    dlg:add_button("Close", close, 4, 14, 1, 1)

    status_label = dlg:add_label("Ready.", 1, 15, 4, 1)
    rebuild_list()
    dlg:show()
end

function deactivate()
    if export_state and vlm then
        for _, job in ipairs(export_state.jobs) do
            if job.state == "Exporting" then
                run_vlm("control " .. job.job_name .. " stop")
            end
            run_vlm("del " .. job.job_name)
        end
        export_state = nil
    end
    if dlg then
        dlg:hide()
        dlg = nil
    end
end

function close()
    vlc.deactivate()
end
