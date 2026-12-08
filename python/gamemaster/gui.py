"""Tkinter front end: the same scanner with an AI scan box on top."""

from __future__ import annotations

import queue
import threading
import time
import tkinter as tk
from tkinter import messagebox, simpledialog, ttk

from .ai import DeepSeekClient
from .config import ConfigError, load_config, require_api_key
from .planner import Planner
from .process import ProcessError, list_processes
from .scanner import ScanFilter, ScanType, format_record
from .session import Session

FONT = ("Segoe UI", 9)
MONO = ("Consolas", 9)


class App:
    def __init__(self, root: tk.Tk, config_path: str | None = None) -> None:
        self.root = root
        self.config_path = config_path
        self.session = Session()
        self.processes = []
        self._scanning = False
        self._last_progress = 0.0
        self._ui_queue: queue.Queue = queue.Queue()

        root.title("Game Master - Python memory scanner with AI scan")
        root.geometry("1040x860")
        root.minsize(880, 680)
        self._build_ui()
        self._refresh_processes()
        self._update_buttons()
        self.root.after(50, self._poll_ui_queue)

    # -- thread-safe UI updates -------------------------------------------

    def _post(self, callback) -> None:
        """Called from worker threads; the callback runs on the Tk thread."""
        self._ui_queue.put(callback)

    def _poll_ui_queue(self) -> None:
        try:
            while True:
                callback = self._ui_queue.get_nowait()
                callback()
        except queue.Empty:
            pass
        self.root.after(50, self._poll_ui_queue)

    # -- UI ----------------------------------------------------------------

    def _build_ui(self) -> None:
        style = ttk.Style()
        style.configure(".", font=FONT)

        outer = ttk.Frame(self.root, padding=8)
        outer.pack(fill="both", expand=True)

        # Target process ---------------------------------------------------
        target = ttk.LabelFrame(outer, text="Target process", padding=6)
        target.pack(fill="x")

        self.process_var = tk.StringVar()
        self.process_combo = ttk.Combobox(
            target, textvariable=self.process_var, state="readonly", width=95
        )
        self.process_combo.grid(row=0, column=0, columnspan=3, sticky="we", padx=(0, 6))
        target.columnconfigure(0, weight=1)

        ttk.Button(target, text="Refresh", command=self._refresh_processes).grid(
            row=0, column=3, padx=3
        )
        self.attach_button = ttk.Button(target, text="Attach", command=self._attach)
        self.attach_button.grid(row=0, column=4)

        self.status_var = tk.StringVar(value="Not attached.")
        ttk.Label(target, textvariable=self.status_var, foreground="#444").grid(
            row=1, column=0, columnspan=5, sticky="w", pady=(6, 0)
        )

        # AI scan ----------------------------------------------------------
        ai = ttk.LabelFrame(outer, text="AI scan (DeepSeek)", padding=6)
        ai.pack(fill="x", pady=(8, 0))
        ai.columnconfigure(0, weight=1)

        ttk.Label(
            ai,
            text="Describe what you see in the game, e.g. "
            '"gold 4200, ammo 30 out of 120, health 75/100"',
        ).grid(row=0, column=0, columnspan=3, sticky="w")

        self.ai_text = tk.Text(ai, height=3, font=FONT, wrap="word")
        self.ai_text.grid(row=1, column=0, columnspan=3, sticky="we", pady=4)
        self.ai_text.insert("1.0", "")

        self.ai_scan_button = ttk.Button(
            ai, text="AI Scan", command=self._ai_scan
        )
        self.ai_scan_button.grid(row=2, column=1, sticky="e", padx=3)
        self.ai_next_button = ttk.Button(
            ai, text="AI Next", command=self._ai_next, state="disabled"
        )
        self.ai_next_button.grid(row=2, column=2, sticky="e")

        self.plan_text = tk.Text(ai, height=4, font=MONO, wrap="word", state="disabled")
        self.plan_text.grid(row=3, column=0, columnspan=3, sticky="we", pady=(4, 0))
        self._show_plan(
            "AI plans and reasoning appear here. Configure DeepSeek with\n"
            "  python -m gamemaster config init"
        )

        # Manual scan ------------------------------------------------------
        scan = ttk.LabelFrame(outer, text="Scan", padding=6)
        scan.pack(fill="x", pady=(8, 0))

        ttk.Label(scan, text="Value:").grid(row=0, column=0, sticky="w")
        self.value_entry = ttk.Entry(scan, width=24, font=FONT)
        self.value_entry.grid(row=0, column=1, padx=(3, 10), sticky="w")

        ttk.Label(scan, text="Type:").grid(row=0, column=2, sticky="w")
        self.type_combo = ttk.Combobox(
            scan,
            values=[t.value for t in ScanType],
            state="readonly",
            width=8,
        )
        self.type_combo.set(ScanType.INT32.value)
        self.type_combo.grid(row=0, column=3, padx=(3, 10))

        ttk.Label(scan, text="Filter:").grid(row=0, column=4, sticky="w")
        self.filter_combo = ttk.Combobox(
            scan,
            values=[f.value for f in ScanFilter],
            state="readonly",
            width=11,
        )
        self.filter_combo.set(ScanFilter.EXACT.value)
        self.filter_combo.grid(row=0, column=5, padx=(3, 10))

        self.first_button = ttk.Button(scan, text="First Scan", command=self._first_scan)
        self.first_button.grid(row=0, column=6, padx=2)
        self.next_button = ttk.Button(scan, text="Next Scan", command=self._next_scan)
        self.next_button.grid(row=0, column=7, padx=2)
        self.new_button = ttk.Button(scan, text="New", command=self._new_scan)
        self.new_button.grid(row=0, column=8, padx=2)

        self.aligned_var = tk.BooleanVar(value=True)
        self.mapped_var = tk.BooleanVar(value=False)
        ttk.Checkbutton(
            scan, text="Fast scan (4-byte aligned)", variable=self.aligned_var
        ).grid(row=1, column=0, columnspan=3, sticky="w", pady=(6, 0))
        ttk.Checkbutton(
            scan, text="Include mapped memory", variable=self.mapped_var
        ).grid(row=1, column=3, columnspan=3, sticky="w", pady=(6, 0))

        self.found_var = tk.StringVar(value="Found: 0")
        ttk.Label(scan, textvariable=self.found_var).grid(
            row=1, column=6, columnspan=3, sticky="e"
        )

        # Results ----------------------------------------------------------
        results_frame = ttk.LabelFrame(outer, text="Scan results", padding=6)
        results_frame.pack(fill="both", expand=True, pady=(8, 0))

        self.results_tree = ttk.Treeview(
            results_frame,
            columns=("row", "address", "value"),
            show="headings",
            height=6,
            selectmode="browse",
        )
        for column, title, width, anchor in (
            ("row", "#", 50, "e"),
            ("address", "Address", 190, "w"),
            ("value", "Value", 160, "w"),
        ):
            self.results_tree.heading(column, text=title)
            self.results_tree.column(column, width=width, anchor=anchor)
        self.results_tree.grid(row=0, column=0, sticky="nsew")
        results_scroll = ttk.Scrollbar(
            results_frame, orient="vertical", command=self.results_tree.yview
        )
        results_scroll.grid(row=0, column=1, sticky="ns")
        self.results_tree.configure(yscrollcommand=results_scroll.set)
        results_frame.rowconfigure(0, weight=1)
        results_frame.columnconfigure(0, weight=1)
        self.results_tree.bind("<Double-1>", self._write_selected_result)

        # Saved addresses --------------------------------------------------
        saved_frame = ttk.LabelFrame(
            outer, text="Saved addresses - double-click Freeze to toggle", padding=6
        )
        saved_frame.pack(fill="both", expand=True, pady=(8, 0))

        self.saved_tree = ttk.Treeview(
            saved_frame,
            columns=("freeze", "address", "type", "value", "label"),
            show="headings",
            height=4,
            selectmode="browse",
        )
        for column, title, width, anchor in (
            ("freeze", "Freeze", 60, "center"),
            ("address", "Address", 190, "w"),
            ("type", "Type", 70, "w"),
            ("value", "Value", 120, "w"),
            ("label", "Label", 200, "w"),
        ):
            self.saved_tree.heading(column, text=title)
            self.saved_tree.column(column, width=width, anchor=anchor)
        self.saved_tree.grid(row=0, column=0, columnspan=5, sticky="nsew")
        saved_scroll = ttk.Scrollbar(
            saved_frame, orient="vertical", command=self.saved_tree.yview
        )
        saved_scroll.grid(row=0, column=5, sticky="ns")
        self.saved_tree.configure(yscrollcommand=saved_scroll.set)
        saved_frame.rowconfigure(0, weight=1)
        saved_frame.columnconfigure(0, weight=1)

        ttk.Button(saved_frame, text="Write", command=self._write_saved).grid(
            row=1, column=0, sticky="w", pady=(6, 0)
        )
        ttk.Button(saved_frame, text="Freeze", command=self._toggle_freeze).grid(
            row=1, column=1, sticky="w", pady=(6, 0)
        )
        ttk.Button(saved_frame, text="Remove", command=self._remove_saved).grid(
            row=1, column=2, sticky="w", pady=(6, 0)
        )
        ttk.Button(saved_frame, text="Clear all", command=self._clear_saved).grid(
            row=1, column=3, sticky="w", pady=(6, 0)
        )
        ttk.Button(saved_frame, text="Nearby", command=self._show_nearby).grid(
            row=1, column=4, sticky="w", pady=(6, 0)
        )

        # Status bar -------------------------------------------------------
        self.bottom_var = tk.StringVar(value="Ready.")
        ttk.Label(outer, textvariable=self.bottom_var, foreground="#333").pack(
            fill="x", pady=(6, 0)
        )

        self.root.protocol("WM_DELETE_WINDOW", self._on_close)

    # -- process list ------------------------------------------------------

    def _refresh_processes(self) -> None:
        self.status_var.set("Refreshing process list...")
        self.root.update_idletasks()
        try:
            self.processes = list_processes(include_services=False)
        except OSError as exc:
            self.status_var.set(f"Could not list processes: {exc}")
            return
        labels = [process.label() for process in self.processes]
        self.process_combo.configure(values=labels)
        if labels and not self.process_var.get():
            self.process_combo.current(0)
        self.status_var.set(f"{len(labels)} processes. Pick one and Attach.")

    def _attach(self) -> None:
        index = self.process_combo.current()
        if index < 0:
            messagebox.showinfo("Attach", "Choose a process first.")
            return
        info = self.processes[index]
        try:
            self.session.attach(info.pid)
        except ProcessError as exc:
            messagebox.showerror("Attach failed", str(exc))
            return
        self.session.stype = ScanType.parse(self.type_combo.get())
        self.status_var.set(
            f"Attached to {info.name} (pid {info.pid}), "
            f"{32 if self.session.memory.is_32bit else 64}-bit."
        )
        if self.session.saved:
            self._set_bottom(f"Restored {len(self.session.saved)} saved address(es).")
        self._refresh_saved()
        self._clear_results()
        self._update_buttons()

    # -- scan --------------------------------------------------------------

    def _first_scan(self) -> None:
        if not self.session.attached():
            messagebox.showinfo("Scan", "Attach to a process first.")
            return
        value = self.value_entry.get().strip()
        if not value:
            messagebox.showinfo("Scan", "Enter the value you can see in-game.")
            return
        try:
            stype = ScanType.parse(self.type_combo.get())
            self.session.stype = stype
        except ValueError as exc:
            messagebox.showerror("Scan", str(exc))
            return

        # Read Tk variables on the UI thread; touching them from the worker
        # raises "main thread is not in main loop".
        aligned = self.aligned_var.get()
        include_mapped = self.mapped_var.get()

        def work():
            return self.session.first_scan(
                value,
                stype,
                aligned=aligned,
                include_mapped=include_mapped,
            )

        self._start_scan(work, "First scan")

    def _next_scan(self) -> None:
        if self.session.results is None:
            messagebox.showinfo("Scan", "Run a first scan first.")
            return
        try:
            chosen = ScanFilter.parse(self.filter_combo.get())
        except ValueError as exc:
            messagebox.showerror("Scan", str(exc))
            return
        value = self.value_entry.get().strip() or None
        if chosen is ScanFilter.EXACT and not value:
            messagebox.showinfo("Scan", "Exact filtering needs the new value.")
            return

        def work():
            return self.session.next_scan(chosen, value)

        self._start_scan(work, f"Next scan ({chosen.value})")

    def _new_scan(self) -> None:
        self.session.reset_scan()
        self._clear_results()
        self._set_bottom("Scan results cleared. Saved addresses are untouched.")
        self._update_buttons()

    def _start_scan(self, work, label: str) -> None:
        if self._scanning:
            return
        self._scanning = True
        self.found_var.set(f"{label}: working...")
        self._set_bottom(f"{label} running...")
        self._update_buttons()
        self.session.set_progress(self._on_progress)

        def runner():
            started = time.perf_counter()
            try:
                results = work()
            except Exception as exc:  # reported on the UI thread
                self._post(lambda exc=exc: self._scan_failed(exc))
                return
            elapsed = time.perf_counter() - started
            self._post(lambda: self._scan_done(results, elapsed))

        threading.Thread(target=runner, daemon=True).start()

    def _on_progress(self, done: int, total: int) -> None:
        now = time.perf_counter()
        if now - self._last_progress < 0.1 and done < total:
            return
        self._last_progress = now
        percent = int(done * 100 / total) if total else 100
        text = (
            f"Scanning {percent}%  "
            f"({done // (1024 * 1024):,} / {total // (1024 * 1024):,} MB)"
        )
        self._post(lambda: self.found_var.set(text))

    def _scan_done(self, results, elapsed: float) -> None:
        self._scanning = False
        self.session.set_progress(None)
        self._refresh_results()
        capped = " [capped]" if results.truncated else ""
        self.found_var.set(f"Found: {results.count:,}{capped}")
        self._set_bottom(
            f"Scan finished in {elapsed:.2f}s: {results.count:,} candidate(s)."
        )
        self._update_buttons()

    def _scan_failed(self, exc: Exception) -> None:
        self._scanning = False
        self.session.set_progress(None)
        self.found_var.set("Found: 0")
        self._set_bottom(f"Scan failed: {exc}")
        messagebox.showerror("Scan failed", str(exc))
        self._update_buttons()

    # -- results and saved tables -----------------------------------------

    def _clear_results(self) -> None:
        for item in self.results_tree.get_children():
            self.results_tree.delete(item)

    def _refresh_results(self) -> None:
        self._clear_results()
        if self.session.results is None:
            return
        for index in range(min(self.session.results.count, 2000)):
            record = self.session.results.record_at(index)
            self.results_tree.insert(
                "",
                "end",
                iid=str(index),
                values=(
                    index + 1,
                    f"0x{self.session.results.addresses[index]:016X}",
                    format_record(
                        self.session.results.stype,
                        record,
                        self.session.results.array_length,
                    ),
                ),
            )

    def _refresh_saved(self) -> None:
        for item in self.saved_tree.get_children():
            self.saved_tree.delete(item)
        for index, entry in enumerate(self.session.saved):
            self.saved_tree.insert(
                "",
                "end",
                iid=str(index),
                values=(
                    "on" if entry.frozen else "",
                    f"0x{entry.address:016X}",
                    entry.stype,
                    self.session.live_value(entry),
                    entry.label,
                ),
            )

    def _selected_result(self) -> int | None:
        selection = self.results_tree.selection()
        return int(selection[0]) if selection else None

    def _selected_saved(self) -> int | None:
        selection = self.saved_tree.selection()
        return int(selection[0]) if selection else None

    def _write_selected_result(self, _event=None) -> None:
        index = self._selected_result()
        if index is None:
            return
        new_value = simpledialog.askstring(
            "Write value", "New value:", parent=self.root
        )
        if new_value is None:
            return
        try:
            entry = self.session.write_result(index, new_value)
        except (ValueError, IndexError, ProcessError) as exc:
            messagebox.showerror("Write failed", str(exc))
            return
        self.results_tree.set(str(index), "value", entry.text)
        self._refresh_saved()
        self._set_bottom(f"Wrote 0x{entry.address:X} = {entry.text}.")
        self._update_buttons()

    def _write_saved(self) -> None:
        index = self._selected_saved()
        if index is None:
            return
        entry = self.session.saved[index]
        new_value = simpledialog.askstring(
            "Write value", f"New value for 0x{entry.address:X}:", parent=self.root
        )
        if new_value is None:
            return
        try:
            self.session.write_saved(index, new_value)
        except (ValueError, IndexError, ProcessError) as exc:
            messagebox.showerror("Write failed", str(exc))
            return
        self._refresh_saved()

    def _toggle_freeze(self) -> None:
        index = self._selected_saved()
        if index is None:
            return
        self.session.toggle_freeze(index)
        self._refresh_saved()

    def _remove_saved(self) -> None:
        index = self._selected_saved()
        if index is None:
            return
        self.session.remove_saved(index)
        self._refresh_saved()

    def _clear_saved(self) -> None:
        if not self.session.saved:
            return
        if messagebox.askyesno("Clear", "Remove every saved address?"):
            self.session.clear_saved()
            self._refresh_saved()

    def _show_nearby(self) -> None:
        saved_index = self._selected_saved()
        result_index = self._selected_result()
        if saved_index is not None:
            address = self.session.saved[saved_index].address
        elif result_index is not None and self.session.results is not None:
            address = self.session.results.addresses[result_index]
        else:
            messagebox.showinfo("Nearby", "Select a result or a saved address.")
            return
        try:
            rows = self.session.nearby(address, slots=8)
        except (ProcessError, ValueError) as exc:
            messagebox.showerror("Nearby", str(exc))
            return
        window = tk.Toplevel(self.root)
        window.title(f"Nearby values around 0x{address:X}")
        window.geometry("560x420")
        tree = ttk.Treeview(
            window, columns=("offset", "address", "value", "hex"), show="headings"
        )
        for column, title, width in (
            ("offset", "Offset", 70),
            ("address", "Address", 190),
            ("value", "Value", 110),
            ("hex", "Hex", 160),
        ):
            tree.heading(column, text=title)
            tree.column(column, width=width)
        tree.pack(fill="both", expand=True)
        for row in rows:
            tree.insert(
                "",
                "end",
                values=(
                    f"{row.offset:+d}",
                    f"0x{row.address:016X}",
                    row.value,
                    row.raw_hex,
                ),
            )

    # -- AI ----------------------------------------------------------------

    def _planner(self) -> Planner | None:
        try:
            config = load_config(self.config_path)
            key = require_api_key(config)
        except ConfigError as exc:
            messagebox.showerror("DeepSeek configuration", str(exc))
            return None
        settings = config.deepseek
        client = DeepSeekClient(
            api_key=key,
            model=settings.model,
            base_url=settings.base_url,
            timeout=settings.timeout,
            temperature=settings.temperature,
        )
        return Planner(client)

    def _ai_description(self) -> str | None:
        description = self.ai_text.get("1.0", "end").strip()
        if not description:
            messagebox.showinfo(
                "AI scan", "Describe the values you can see in the game first."
            )
            return None
        return description

    def _ai_scan(self) -> None:
        if not self.session.attached():
            messagebox.showinfo("AI scan", "Attach to a process first.")
            return
        description = self._ai_description()
        if description is None:
            return
        planner = self._planner()
        if planner is None:
            return

        self.ai_scan_button.configure(state="disabled")
        self._show_plan("Asking DeepSeek for a scan plan...")

        def worker():
            plan = planner.plan_scan(description, self.session.memory.process_name)
            results = None
            used = 0
            for used, attempt in enumerate(plan.attempts, 1):
                results = self.session.first_scan(
                    ",".join(attempt.values), attempt.stype
                )
                if results.count:
                    break
            return plan, results, used

        def done(payload):
            plan, results, used = payload
            self.ai_scan_button.configure(state="normal")
            self._show_plan(plan.describe())
            self._scan_done(results, 0.0)
            self._set_bottom(
                f"AI scan ran attempt {used} of {len(plan.attempts)}: "
                f"{plan.attempts[used - 1].describe()}"
            )

        def failed(exc):
            self.ai_scan_button.configure(state="normal")
            self._show_plan(getattr(exc, "args", ["(no detail)"])[0])
            self._set_bottom(f"AI scan failed: {exc}")
            messagebox.showerror("AI scan failed", str(exc))

        self._run_ai(worker, done, failed)

    def _ai_next(self) -> None:
        if self.session.results is None:
            messagebox.showinfo("AI next", "Run a scan first.")
            return
        description = self._ai_description()
        if description is None:
            return
        planner = self._planner()
        if planner is None:
            return

        self.ai_next_button.configure(state="disabled")

        def worker():
            decision = planner.plan_next(
                description,
                self.session.results.stype,
                self.session.results.count,
                self.session.results.array_length,
            )
            values = ",".join(decision.values) if decision.values else None
            results = self.session.next_scan(decision.filter, values)
            return decision, results

        def done(payload):
            decision, results = payload
            self.ai_next_button.configure(state="normal")
            self._show_plan("AI filter: " + decision.describe())
            self._scan_done(results, 0.0)

        def failed(exc):
            self.ai_next_button.configure(state="normal")
            messagebox.showerror("AI next failed", str(exc))
            self._set_bottom(f"AI next failed: {exc}")

        self._run_ai(worker, done, failed)

    def _run_ai(self, worker, done, failed) -> None:
        self.session.set_progress(self._on_progress)

        def runner():
            try:
                payload = worker()
            except Exception as exc:  # reported on the UI thread
                self.session.set_progress(None)
                self._post(lambda exc=exc: failed(exc))
                return
            self.session.set_progress(None)
            self._post(lambda: done(payload))

        threading.Thread(target=runner, daemon=True).start()

    def _show_plan(self, text: str) -> None:
        self.plan_text.configure(state="normal")
        self.plan_text.delete("1.0", "end")
        self.plan_text.insert("1.0", text)
        self.plan_text.configure(state="disabled")

    # -- misc --------------------------------------------------------------

    def _set_bottom(self, text: str) -> None:
        self.bottom_var.set(text)

    def _update_buttons(self) -> None:
        attached = self.session.attached()
        has_results = self.session.results is not None and self.session.results.count > 0
        state = "disabled" if self._scanning or not attached else "normal"
        self.first_button.configure(state=state)
        self.next_button.configure(
            state=state if has_results and not self._scanning else "disabled"
        )
        self.new_button.configure(state="normal" if has_results else "disabled")
        self.attach_button.configure(state="disabled" if self._scanning else "normal")
        self.ai_scan_button.configure(
            state="disabled" if self._scanning or not attached else "normal"
        )
        self.ai_next_button.configure(
            state="normal" if has_results and not self._scanning else "disabled"
        )

    def _on_close(self) -> None:
        try:
            self.session.close()
        finally:
            self.root.destroy()


def run_gui(config_path: str | None = None) -> int:
    root = tk.Tk()
    App(root, config_path=config_path)
    root.mainloop()
    return 0
