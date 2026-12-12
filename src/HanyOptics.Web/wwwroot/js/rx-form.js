// Behaviour for the prescription boxes (Views/Orders/_PrescriptionFields.cshtml): the
// limits, the + / - sign rule, filling the near values from the distance values + ADD, and
// writing a prescription the way the shop wants it (see transposed() below).
//
// The form never guesses how a SAVED row was written on the paper. It rewrites a row only:
//   (a) when a row the person TYPED in is finished (focus leaves its three boxes, or the form
//       is submitted) and it qualifies for the + cylinder way - never while it is half typed;
//   (b) when the person presses the one button under the grid;
//   (c) while the person is inside a row the helper turned IN THIS SESSION, to show them what
//       they typed (the row is turned again when they leave it).
// A saved row is edited exactly as it is shown. To type the doctor's numbers into a row that is
// written with a + cylinder, the person presses «رجّعه زي الدكتور» first.
// Used wherever the boxes appear - the new-order wizard, add-item, the edit-draft-item
// popup and the order popup's الكشف dialog - so it finds everything through data-rx
// attributes inside its own [data-rx-form] container and never by element id (two copies
// can be on the page at once; see order-item-form.js for the same reasoning).
//
// The limits repeat what the server enforces (PrescriptionRules, sp_set_item_prescription).
// They are here so the mistake is shown next to the box instead of after a round trip, and
// they are checked through setCustomValidity, so the browser itself refuses to submit while
// one is broken. The sign rule exists ONLY here: once a value is a number the server can no
// longer tell "+1.50" from "1.50".
(function () {
    const SPH = ['rs', 'ls', 'rns', 'lns'];
    const CYL = ['rc', 'lc', 'rnc', 'lnc'];
    const AXIS = ['ra', 'la', 'rna', 'lna'];
    const PD = ['pd', 'npd'];
    const NEAR = ['rns', 'rnc', 'rna', 'lns', 'lnc', 'lna'];
    // [sphere, cylinder, axis, near sphere, near cylinder, near axis] for each eye
    const EYES = [['rs', 'rc', 'ra', 'rns', 'rnc', 'rna'], ['ls', 'lc', 'la', 'lns', 'lnc', 'lna']];
    // cylinder -> its axis box
    const AXIS_OF = { rc: 'ra', lc: 'la', rnc: 'rna', lnc: 'lna' };

    const ARABIC_DIGITS = '٠١٢٣٤٥٦٧٨٩';

    // What was typed, with Arabic digits, the Arabic decimal sign and a typographic minus
    // turned into the ASCII the server reads.
    function clean(text) {
        return String(text || '')
            .trim()
            .replace(/[٠-٩]/g, d => String(ARABIC_DIGITS.indexOf(d)))
            .replace(/[۰-۹]/g, d => String('۰۱۲۳۴۵۶۷۸۹'.indexOf(d)))
            .replace(/[٫،,]/g, '.')
            .replace(/[−–]/g, '-');
    }

    // {empty} | {bad} | {value, signed}
    function parse(text) {
        const t = clean(text);
        if (t === '') return { empty: true };
        if (!/^[+-]?(\d+(\.\d*)?|\.\d+)$/.test(t)) return { bad: true };
        return { value: parseFloat(t), signed: /^[+-]/.test(t) };
    }

    function isMultiple(value, perUnit) {
        return Math.abs(value * perUnit - Math.round(value * perUnit)) < 1e-9;
    }

    // Sphere/cylinder as written on a prescription: always signed, two decimals; zero bare.
    function signed(value) {
        if (value === 0) return '0.00';
        return (value > 0 ? '+' : '-') + Math.abs(value).toFixed(2);
    }

    // The same lens can be written two ways: sphere + cylinder(-) + axis, or the transposed
    // form - sphere + cylinder, cylinder with the other sign, axis turned by 90. flip() does
    // that for any valid row and gives {s, c, a} (text for the three boxes), or null when a
    // value is missing, unsigned, not a quarter step, out of range, or the axis is not 0..180.
    // Turning the result again gives back the first row, so flip is its own reverse.
    function flip(sphText, cylText, axisText) {
        const s = parse(sphText);
        const c = parse(cylText);
        if (s.value === undefined || c.value === undefined) return null;
        if (!s.signed || !c.signed) return null;
        if (!isMultiple(s.value, 4) || !isMultiple(c.value, 4)) return null;
        if (s.value < -30 || s.value > 30 || c.value < -10 || c.value > 10) return null;
        const axisClean = clean(axisText);
        if (!/^\d+$/.test(axisClean)) return null;
        const axis = parseInt(axisClean, 10);
        if (axis > 180) return null;
        const sph = s.value + c.value;
        if (sph < -30 || sph > 30 || c.value < -10 || c.value > 10) return null;
        return { s: signed(sph), c: signed(-c.value), a: String(axis <= 90 ? axis + 90 : axis - 90) };
    }

    // The shop writes the cylinder with a + sign, so a row with a plus sphere and a minus
    // cylinder smaller than that sphere is turned over. null for any other row (cylinder
    // already +, sphere not + or not bigger than the cylinder, no axis yet, bad value).
    function transposed(sphText, cylText, axisText) {
        const s = parse(sphText);
        const c = parse(cylText);
        if (s.value === undefined || c.value === undefined) return null;
        if (!(s.value > 0 && c.value < 0 && s.value > -c.value)) return null;
        return flip(sphText, cylText, axisText);
    }

    // The reverse of transposed(): a row with a + cylinder written back with a - cylinder.
    function untransposed(sphText, cylText, axisText) {
        const c = parse(cylText);
        if (c.value === undefined || !(c.value > 0)) return null;
        return flip(sphText, cylText, axisText);
    }

    function initRxForm(root) {
        if (!root || root.dataset.rxReady) return;
        root.dataset.rxReady = '1';

        const box = {};
        root.querySelectorAll('[data-rx]').forEach(el => { box[el.dataset.rx] = el; });

        // The message line sits under the grid (data-rx-message); a copy of the markup
        // without one gets a line at the top instead.
        let live = root.querySelector('[data-rx-message]');
        if (!live) {
            live = document.createElement('div');
            live.className = 'field-error';
            live.setAttribute('data-rx-message', '');
            root.insertBefore(live, root.firstChild);
        }

        // The form as a whole is either "turned" (the default: rows that qualify are written the
        // + cylinder way) or "as written" (after the button: the doctor's way, nothing is turned).
        let asWritten = false;
        // The rows the helper turned, "eye + kind": 0d = right distance, 1n = left near.
        const turned = new Set();
        // Rows with something typed since they were last finished.
        const dirty = new Set();
        // A near row is one unit, per eye: the helper fills all three boxes (true) or none of
        // them (false, once the row holds something it would not have written itself).
        const nearAuto = [true, true];
        // The last turn of each row: the axis it had before, and the three boxes it held right
        // after. Turning the row again restores that axis (0 and 180 are the same axis; the number
        // the person wrote is kept) - but only while the row still holds exactly what that turn
        // wrote: a row that was cleared or retyped has no history.
        const lastFlip = new Map();

        // The one note line under the grid, with its one button. Created once and only ever
        // re-worded, so a click is never lost to a redraw.
        let noteHost = root.querySelector('[data-rx-note]');
        if (!noteHost) {
            noteHost = document.createElement('div');
            noteHost.className = 'rx-notes';
            noteHost.setAttribute('data-rx-note', '');
            live.insertAdjacentElement('afterend', noteHost);
        }
        const line = document.createElement('div');
        line.className = 'rx-note rx-note-empty';
        line.setAttribute('aria-hidden', 'true');
        const lineText = document.createElement('span');
        lineText.textContent = '';
        const lineBtn = document.createElement('button');
        lineBtn.type = 'button';
        lineBtn.className = 'btn btn-outline btn-sm';
        lineBtn.textContent = 'أعده كما كتبه الطبيب';
        lineBtn.tabIndex = -1;
        line.append(lineText, lineBtn);
        noteHost.appendChild(line);

        // The message for one box, or '' when it is fine. Written for the person at the
        // counter: what is wrong and what a right value looks like.
        function problem(key) {
            const p = parse(box[key].value);
            if (p.empty) {
                // An axis is required once its cylinder has a value other than zero.
                const cyl = Object.keys(AXIS_OF).find(c => AXIS_OF[c] === key);
                if (cyl) {
                    const c = parse(box[cyl].value);
                    if (c.value !== undefined && c.value !== 0) return 'اكتب المحور (AXIS)، فقد كُتبت قيمة للأسطواني بدون محور';
                }
                return '';
            }
            if (p.bad) return 'القيمة المكتوبة غير مفهومة، اكتب رقمًا فقط';

            if (SPH.includes(key)) {
                if (p.value < -30 || p.value > 30 || !isMultiple(p.value, 4))
                    return 'يجب أن يكون الكروي (SPH) بين -30 و+30 ومن مضاعفات 0.25';
                if (p.value !== 0 && !p.signed) return 'اكتب الإشارة (+ أو -) قبل الرقم، مثل +1.50 أو -2.25';
            } else if (CYL.includes(key)) {
                if (p.value < -10 || p.value > 10 || !isMultiple(p.value, 4))
                    return 'يجب أن يكون الأسطواني (CYL) بين -10 و+10 ومن مضاعفات 0.25';
                if (p.value !== 0 && !p.signed) return 'اكتب الإشارة (+ أو -) قبل الرقم، مثل +0.75 أو -0.50';
            } else if (AXIS.includes(key)) {
                if (!/^\d+$/.test(clean(box[key].value)) || p.value < 0 || p.value > 180)
                    return 'يجب أن يكون المحور (AXIS) رقمًا صحيحًا بين 0 و180';
            } else if (key === 'add') {
                if (p.value < 0.25 || p.value > 4 || !isMultiple(p.value, 4))
                    return 'يجب أن تكون قيمة ADD بين 0.25 و4.00 ومن مضاعفات 0.25';
            } else if (PD.includes(key)) {
                if (p.value < 40 || p.value > 80 || !isMultiple(p.value, 2))
                    return 'يجب أن تكون قيمة PD بين 40 و80 ومن مضاعفات 0.5، مثل 64 أو 62.5';
            }
            return '';
        }

        // The box turns red as soon as what is in it is wrong (a box left empty is only red
        // when it is required, e.g. an axis whose cylinder has a value).
        function validate(key) {
            const msg = problem(key);
            box[key].setCustomValidity(msg);
            // A lone sign or a trailing point is a number still being typed: not red yet.
            const typing = /^[+\-−]?\.?$|\.$/.test(box[key].value.trim()) && document.activeElement === box[key];
            box[key].classList.toggle('input-error', msg !== '' && !typing);
        }

        function validateAll() {
            Object.keys(box).forEach(validate);
        }

        function showFirstProblem() {
            const bad = Object.keys(box).find(key => box[key].validationMessage);
            live.textContent = bad ? box[bad].validationMessage : '';
        }

        // Tidies what was typed once the box is left: Latin digits, two decimals for powers.
        // An unsigned non-zero sphere/cylinder is left exactly as typed - it is flagged, and
        // adding the sign for the user would defeat the rule. A power that is not a quarter step
        // is left exactly as typed too (never rounded into a valid-looking number): it is flagged.
        function tidy(key) {
            const el = box[key];
            const p = parse(el.value);
            if (p.empty || p.bad) return;
            if (SPH.includes(key) || CYL.includes(key)) {
                if ((p.signed || p.value === 0) && isMultiple(p.value, 4)) el.value = signed(p.value);
                else el.value = clean(el.value);
            } else if (AXIS.includes(key)) {
                el.value = clean(el.value);
            } else if (key === 'add') {
                el.value = isMultiple(p.value, 4) ? p.value.toFixed(2) : clean(el.value);
            } else {
                el.value = String(p.value);
            }
        }

        function rowKeys(eye, kind) {
            return kind === 'd' ? EYES[eye].slice(0, 3) : EYES[eye].slice(3);
        }

        function rowValues(eye, kind) {
            return rowKeys(eye, kind).map(key => box[key].value);
        }

        function writeRow(eye, kind, row) {
            const keys = rowKeys(eye, kind);
            box[keys[0]].value = row.s;
            box[keys[1]].value = row.c;
            box[keys[2]].value = row.a;
        }

        function rowLabel(id) {
            return (id[0] === '0' ? 'اليمين' : 'اليسار') + ' ' + (id[1] === 'd' ? 'البعيد' : 'القريب');
        }

        // `t` is the result of turning the row `id` whose boxes hold `v`. When the row still holds
        // exactly what its last turn wrote, and `t` has the same axis as before that turn (mod 180),
        // the axis the person wrote is put back. Remembers this turn and returns `t`.
        function flipRow(id, v, t) {
            const now = v.map(x => String(x).trim());
            const last = lastFlip.get(id);
            if (last && last.after.every((x, i) => x === now[i]) && Number(last.before) % 180 === Number(t.a) % 180) t.a = last.before;
            lastFlip.set(id, { before: now[2], after: [t.s, t.c, t.a] });
            return t;
        }

        // A row written the + cylinder way (+ sphere, + cylinder) that can be turned back.
        function looksPlus(v) {
            const s = parse(v[0]);
            const c = parse(v[1]);
            return s.value !== undefined && c.value !== undefined && s.value > 0 && c.value > 0
                && !!untransposed(v[0], v[1], v[2]);
        }

        // The rows that are written the + cylinder way right now, by what the boxes hold:
        // saved rows, typed rows, rows the helper turned.
        function plusRows() {
            const ids = [];
            EYES.forEach((keys, eye) => {
                ['d', 'n'].forEach(kind => {
                    if (looksPlus(rowValues(eye, kind))) ids.push(eye + kind);
                });
            });
            return ids;
        }

        // Near = distance + ADD for the sphere; cylinder and axis do not change with ADD,
        // so they are copied. Only while ADD is a usable number - without it there is
        // nothing to derive a near prescription from.
        // What the helper would put in each near box right now, key -> text, before any turning.
        function baseNear() {
            const add = parse(box.add.value);
            const useAdd = add.value !== undefined && add.value > 0;
            const out = {};

            EYES.forEach(([s, c, a, ns, nc, na]) => {
                const sph = parse(box[s].value);
                const cyl = parse(box[c].value);
                const axis = parse(box[a].value);

                out[ns] = useAdd && sph.value !== undefined ? signed(sph.value + add.value) : '';
                out[nc] = useAdd && cyl.value !== undefined ? signed(cyl.value) : '';
                out[na] = useAdd && axis.value !== undefined && /^\d+$/.test(clean(box[a].value))
                    ? String(axis.value) : '';
            });
            return out;
        }

        // The near row the helper would write for one eye now: {row, isTurned}.
        function autoRow(eye, base) {
            const [, , , ns, nc, na] = EYES[eye];
            const row = { s: base[ns], c: base[nc], a: base[na] };
            const t = asWritten ? null : transposed(row.s, row.c, row.a);
            return { row: t || row, isTurned: !!t };
        }

        // Fills the near row of each eye whose near row is the helper's: all three boxes. `only` is
        // the eye whose distance row just changed; without it (ADD changed, or the button was
        // pressed) both eyes follow. A near row of an eye nobody touched is never rewritten.
        function fillNear(only) {
            const base = baseNear();
            EYES.forEach((keys, eye) => {
                if (only !== undefined && only !== eye) return;
                if (!nearAuto[eye]) return;
                const { row, isTurned } = autoRow(eye, base);
                writeRow(eye, 'n', row);
                if (isTurned) {
                    turned.add(eye + 'n');
                    lastFlip.set(eye + 'n', { before: base[EYES[eye][5]], after: [row.s, row.c, row.a] });
                } else {
                    turned.delete(eye + 'n');
                }
            });
            drawLine();
        }

        // After something was typed in a near box: a row that holds only what the helper would
        // write stays the helper's; any other row is the user's; an empty row goes back.
        function updateNearMode(eye) {
            const vals = rowValues(eye, 'n').map(v => v.trim());
            if (vals.every(v => v === '')) { nearAuto[eye] = true; return; }
            const { row } = autoRow(eye, baseNear());
            nearAuto[eye] = vals[0] === row.s && vals[1] === row.c && vals[2] === row.a;
        }

        // Would any row be turned if the form were not "as written"?
        function anyQualifies() {
            const base = baseNear();
            return EYES.some((keys, eye) => {
                const d = rowValues(eye, 'd');
                if (transposed(d[0], d[1], d[2])) return true;
                const n = nearAuto[eye] ? [base[keys[3]], base[keys[4]], base[keys[5]]] : rowValues(eye, 'n');
                return !!transposed(n[0], n[1], n[2]);
            });
        }

        // The one line: what was turned and the button that undoes it - or, once undone,
        // the button that turns again. Hidden when there is nothing to say.
        function drawLine() {
            let text = '';
            let button = '';
            if (!asWritten) {
                const rows = plusRows();
                if (rows.length > 0) {
                    text = 'مكتوب بالإشارتين + (' + rows.map(rowLabel).join('، ') + ')';
                    button = 'أعده كما كتبه الطبيب';
                }
            } else if (anyQualifies()) {
                text = 'مكتوب كما كتبه الطبيب';
                button = 'حوِّله إلى الإشارتين +';
            }
            // The line keeps its place and its height whether or not it has anything to say, so
            // the buttons below it never move under a press.
            const empty = text === '';
            line.classList.toggle('rx-note-empty', empty);
            line.setAttribute('aria-hidden', empty ? 'true' : 'false');
            lineText.textContent = text;
            lineText.title = text;
            if (!empty) lineBtn.textContent = button;
        }

        // A row the user finished (left, or the form is being sent): turn it when it qualifies.
        // Rows nothing was typed in are never touched, and nothing is turned "as written".
        // An automatic near row is not turned here - fillNear writes it already turned.
        function finishRow(eye, kind) {
            const id = eye + kind;
            if (!dirty.has(id)) return;
            dirty.delete(id);
            const locked = root.classList.contains('rx-locked');
            // Whether a near row is the helper's is decided here too, from what the boxes hold now:
            // the box being left may not have fired its change event yet - also when nothing is
            // turned here ("as written"), so a hand-typed near row is not refilled later.
            if (kind === 'n' && !locked) updateNearMode(eye);
            if (asWritten || locked) return;
            if (kind === 'n' && nearAuto[eye]) return;
            const v = rowValues(eye, kind);
            const t = transposed(v[0], v[1], v[2]);
            if (t) {
                writeRow(eye, kind, flipRow(id, v, t));
                turned.add(id);
            } else {
                turned.delete(id);
            }
            if (kind === 'n') updateNearMode(eye);
            fillNear(eye);
            validateAll();
            showFirstProblem();
            drawLine();
        }

        // Entering a row the helper turned in this session: it is shown the doctor's way again, so
        // that what the person types (the doctor's numbers) goes into a row written the doctor's
        // way; it is turned again when they leave the row. Without this, correcting one box of a
        // turned row would mix the two ways and save a different lens. A SAVED row is never opened
        // like this: the form cannot know how it was written, so it is edited as it is shown.
        function openForEdit(eye, kind) {
            const id = eye + kind;
            if (asWritten || root.classList.contains('rx-locked') || !turned.has(id)) return;
            const v = rowValues(eye, kind);
            const u = untransposed(v[0], v[1], v[2]);
            if (!u) return;
            writeRow(eye, kind, flipRow(id, v, u));
            turned.delete(id);
            dirty.add(id);
            if (kind === 'n') nearAuto[eye] = false;
            drawLine();
        }

        function finishAll() {
            EYES.forEach((keys, eye) => { finishRow(eye, 'd'); finishRow(eye, 'n'); });
        }

        // The button. Back to the doctor's way: every turned row that is the user's to hold
        // (distance rows, hand-typed near rows) is flipped back, automatic near rows are simply
        // written again untouched. Forward again: every qualifying row is turned.
        function toggle() {
            // A form locked to the invoice's prescription (readOnly boxes) is not turned by hand.
            if (root.classList.contains('rx-locked') || line.classList.contains('rx-note-empty')) return;
            // First decide which near rows are the person's: one being typed in has not been left
            // yet (the button keeps the focus), so finishRow has not run for it. Without this an
            // edited near row still counts as the helper's and is not turned with the others.
            EYES.forEach((keys, eye) => { if (dirty.has(eye + 'n')) updateNearMode(eye); });
            if (!asWritten) {
                plusRows().forEach(id => {
                    const eye = Number(id[0]);
                    const kind = id[1];
                    if (kind === 'n' && nearAuto[eye]) return;
                    const v = rowValues(eye, kind);
                    const t = untransposed(v[0], v[1], v[2]);
                    if (t) writeRow(eye, kind, flipRow(id, v, t));
                });
                asWritten = true;
                turned.clear();
            } else {
                asWritten = false;
                EYES.forEach((keys, eye) => {
                    ['d', 'n'].forEach(kind => {
                        if (kind === 'n' && nearAuto[eye]) return;
                        const v = rowValues(eye, kind);
                        const t = transposed(v[0], v[1], v[2]);
                        if (t) { writeRow(eye, kind, flipRow(eye + kind, v, t)); turned.add(eye + kind); }
                    });
                });
            }
            // A near row that was opened or typed in: decide now whether it is the helper's again
            // (the button is not "leaving the row", so finishRow does not run for it).
            EYES.forEach((keys, eye) => { if (dirty.has(eye + 'n')) updateNearMode(eye); });
            dirty.clear();
            fillNear();
            validateAll();
            showFirstProblem();
            // The press leaves the focus in the box the person was in, so entering that row never
            // happens: if the button just turned it, show it the doctor's way again right away, as
            // entering it would (what is typed next is the doctor's numbers).
            const active = document.activeElement;
            const activeKey = active && root.contains(active) && active.dataset ? active.dataset.rx : undefined;
            const activeEye = EYES.findIndex(row => row.includes(activeKey));
            if (activeEye >= 0) openForEdit(activeEye, NEAR.includes(activeKey) ? 'n' : 'd');
        }

        // The click does the work; the press must not take the focus away first, or the box
        // being left would finish its row (and redraw) before the click lands.
        lineBtn.addEventListener('mousedown', e => e.preventDefault());
        lineBtn.addEventListener('click', toggle);

        // Is the saved near row of this eye the helper's? Its three boxes must match, as a
        // whole, the row the helper would write untouched or turned. Anything else is the user's.
        function modeAtStart(eye) {
            const vals = rowValues(eye, 'n').map(v => v.trim());
            if (vals.every(v => v === '')) return true;
            const [, , , ns, nc, na] = EYES[eye];
            const base = baseNear();
            const plain = { s: base[ns], c: base[nc], a: base[na] };
            const t = transposed(plain.s, plain.c, plain.a);
            const same = r => r && vals[0] === r.s && vals[1] === r.c && vals[2] === r.a;
            return same(plain) || same(t);
        }

        // Puts the form in its "just opened" state from whatever the boxes hold now: saved values
        // get their "+" back, PD is shown the way it is typed, nothing is turned, and each near
        // row is the helper's or the user's as a whole. Nothing is rewritten here. Runs when the
        // form opens and again when something else fills the boxes without events
        // (the «نفس كشف الفاتورة» tick in order-item-form.js sends 'rx-reset').
        function resetState() {
            asWritten = false;
            turned.clear();
            dirty.clear();
            lastFlip.clear();

            // Saved values arrive without their "+" (the database keeps numbers, not text).
            // They are known-good, so the sign is put back instead of being flagged as missing.
            SPH.concat(CYL).forEach(key => {
                const p = parse(box[key].value);
                if (p.value !== undefined && (!p.signed || isMultiple(p.value, 4))) box[key].value = signed(p.value);
            });

            // The page writes PD as 62.0; the box shows it the way it is typed (62, 62.5).
            PD.filter(key => box[key]).forEach(key => {
                const p = parse(box[key].value);
                if (p.value !== undefined && !p.bad) box[key].value = String(p.value);
            });

            EYES.forEach((keys, eye) => { nearAuto[eye] = modeAtStart(eye); });
            drawLine();
        }

        resetState();
        root.addEventListener('rx-reset', function () {
            resetState();
            validateAll();
            showFirstProblem();
        });

        Object.keys(box).forEach(key => {
            const el = box[key];
            const eye = EYES.findIndex(row => row.includes(key));
            const kind = NEAR.includes(key) ? 'n' : 'd';

            el.addEventListener('input', function () {
                if (eye >= 0) {
                    dirty.add(eye + kind);
                    // Typing in a row starts its history over: what is typed is the person's own, even
                    // when it happens to read like what an earlier turn wrote.
                    lastFlip.delete(eye + kind);
                }
                validate(key);
                // Say what is wrong with the box being typed in, as it is typed.
                // (a lone sign or a trailing point is a number still being typed: no message yet)
                live.textContent = /^[+\-−]?\.?$|\.$/.test(el.value.trim()) ? '' : el.validationMessage;
            });

            el.addEventListener('blur', function () { validate(key); });

            // A box was changed: tidy it, let the near row follow, and say what is wrong. The row
            // itself is turned later, when it is finished (see the focusout listener).
            el.addEventListener('change', function () {
                tidy(key);
                if (eye >= 0) {
                    dirty.add(eye + kind);
                    if (kind === 'n') updateNearMode(eye);
                }
                // PD does not touch the near sphere/cylinder/axis, so it never rewrites them.
                if (!PD.includes(key)) fillNear(eye >= 0 ? eye : undefined);
                validateAll();
                showFirstProblem();
            });
        });

        // Focus leaving one row's three boxes for another element finishes that row. Moving between
        // the row's own boxes (Tab) does not, and focus going nowhere (a click on a blank part of the
        // page, another window) does not either: the person is still in the middle of the row, and
        // the row is finished by the next box they enter or by the send.
        root.addEventListener('focusout', function (e) {
            const key = e.target && e.target.dataset ? e.target.dataset.rx : undefined;
            if (!key || !e.relatedTarget) return;
            const eye = EYES.findIndex(row => row.includes(key));
            if (eye < 0) return;
            const kind = NEAR.includes(key) ? 'n' : 'd';
            if (rowKeys(eye, kind).some(k => box[k] === e.relatedTarget)) return;
            finishRow(eye, kind);
        });

        // Entering a box: every other row that was typed in is finished, and a turned row being
        // entered is shown the doctor's way for the edit.
        root.addEventListener('focusin', function (e) {
            const key = e.target && e.target.dataset ? e.target.dataset.rx : undefined;
            if (!key) return;
            const eye = EYES.findIndex(row => row.includes(key));
            const kind = NEAR.includes(key) ? 'n' : 'd';
            EYES.forEach((keys, ey) => {
                ['d', 'n'].forEach(kd => { if (ey !== eye || kd !== kind) finishRow(ey, kd); });
            });
            if (eye >= 0) openForEdit(eye, kind);
        });

        // Pressing Enter (or any send) finishes every row first, before the page's own submit
        // handlers read the boxes.
        document.addEventListener('submit', function onSubmit(e) {
            // A popup that was drawn again leaves its old copy behind: stop listening for it.
            if (!root.isConnected) { document.removeEventListener('submit', onSubmit, true); return; }
            if (e.target && e.target.contains && e.target.contains(root)) finishAll();
        }, true);

        // The browser refuses to submit while a box is invalid: say what is wrong.
        root.addEventListener('invalid', showFirstProblem, true);

        validateAll();
    }

    window.initRxForm = initRxForm;
    document.querySelectorAll('[data-rx-form]').forEach(initRxForm);
})();
