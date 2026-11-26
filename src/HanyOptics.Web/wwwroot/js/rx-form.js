// Behaviour for the prescription boxes (Views/Orders/_PrescriptionFields.cshtml): the
// limits, the + / - sign rule, and filling the near values from the distance values + ADD.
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

    function initRxForm(root) {
        if (!root || root.dataset.rxReady) return;
        root.dataset.rxReady = '1';

        const box = {};
        root.querySelectorAll('[data-rx]').forEach(el => { box[el.dataset.rx] = el; });

        // A near value the user changed on purpose is theirs: the helper stops overwriting
        // it. A value the helper would have written itself stays free to follow the distance
        // values and ADD - including one that was saved earlier or came back after a refused
        // post, so correcting the distance value later does not leave a stale near value.
        const manual = new Set();

        // The message line sits under the grid (data-rx-message); a copy of the markup
        // without one gets a line at the top instead.
        let live = root.querySelector('[data-rx-message]');
        if (!live) {
            live = document.createElement('div');
            live.className = 'field-error';
            live.setAttribute('data-rx-message', '');
            root.insertBefore(live, root.firstChild);
        }

        // The message for one box, or '' when it is fine. Written for the person at the
        // counter: what is wrong and what a right value looks like.
        function problem(key) {
            const p = parse(box[key].value);
            if (p.empty) {
                // An axis is required once its cylinder has a value other than zero.
                const cyl = Object.keys(AXIS_OF).find(c => AXIS_OF[c] === key);
                if (cyl) {
                    const c = parse(box[cyl].value);
                    if (c.value !== undefined && c.value !== 0) return 'اكتب المحور (AXIS) — فيه أسطواني من غير محور';
                }
                return '';
            }
            if (p.bad) return 'القيمة المكتوبة غير مفهومة — اكتب رقمًا فقط';

            if (SPH.includes(key)) {
                if (p.value < -30 || p.value > 30 || !isMultiple(p.value, 4))
                    return 'الكروي (SPH) لازم يكون بين -30 و+30 ومن مضاعفات 0.25';
                if (p.value !== 0 && !p.signed) return 'اكتب الإشارة (+ أو -) قبل الرقم، زي +1.50 أو -2.25';
            } else if (CYL.includes(key)) {
                if (p.value < -10 || p.value > 10 || !isMultiple(p.value, 4))
                    return 'الأسطواني (CYL) لازم يكون بين -10 و+10 ومن مضاعفات 0.25';
                if (p.value !== 0 && !p.signed) return 'اكتب الإشارة (+ أو -) قبل الرقم، زي +0.75 أو -0.50';
            } else if (AXIS.includes(key)) {
                if (!/^\d+$/.test(clean(box[key].value)) || p.value < 0 || p.value > 180)
                    return 'المحور (AXIS) لازم يكون رقمًا صحيحًا بين 0 و180';
            } else if (key === 'add') {
                if (p.value < 0.25 || p.value > 4 || !isMultiple(p.value, 4))
                    return 'ADD لازم يكون بين 0.25 و4.00 ومن مضاعفات 0.25';
            } else if (PD.includes(key)) {
                if (p.value < 40 || p.value > 80 || !isMultiple(p.value, 2))
                    return 'PD لازم يكون بين 40 و80 ومن مضاعفات 0.5، زي 64 أو 62.5';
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
        // adding the sign for the user would defeat the rule.
        function tidy(key) {
            const el = box[key];
            const p = parse(el.value);
            if (p.empty || p.bad) return;
            if (SPH.includes(key) || CYL.includes(key)) {
                if (p.signed || p.value === 0) el.value = signed(p.value);
                else el.value = clean(el.value);
            } else if (AXIS.includes(key)) {
                el.value = clean(el.value);
            } else if (key === 'add') {
                el.value = p.value.toFixed(2);
            } else {
                el.value = String(p.value);
            }
        }

        function setAuto(key, text) {
            if (!box[key] || manual.has(key)) return;
            box[key].value = text;
        }

        // Near = distance + ADD for the sphere; cylinder and axis do not change with ADD,
        // so they are copied. Only while ADD is a usable number - without it there is
        // nothing to derive a near prescription from.
        // What the helper would put in each near box right now, key -> text.
        function expectedNear() {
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

        function fillNear() {
            const expected = expectedNear();
            NEAR.forEach(key => setAuto(key, expected[key]));
        }

        // Saved values arrive without their "+" (the database keeps numbers, not text).
        // They are known-good, so the sign is put back instead of being flagged as missing.
        SPH.concat(CYL).forEach(key => {
            const p = parse(box[key].value);
            if (p.value !== undefined && !p.signed) box[key].value = signed(p.value);
        });

        // The page writes PD as 62.0; the box shows it the way it is typed (62, 62.5).
        PD.filter(key => box[key]).forEach(key => {
            const p = parse(box[key].value);
            if (p.value !== undefined && !p.bad) box[key].value = String(p.value);
        });

        // Only now (distance values are in their final written form) decide which near boxes
        // hold something the helper would not have written.
        const expectedAtStart = expectedNear();
        NEAR.forEach(key => {
            const typed = box[key].value.trim();
            if (typed !== '' && typed !== expectedAtStart[key]) manual.add(key);
        });

        Object.keys(box).forEach(key => {
            const el = box[key];

            el.addEventListener('input', function (e) {
                if (NEAR.includes(key)) {
                    // A real keystroke makes the box the user's; emptying it hands it back.
                    if (e.isTrusted) {
                        if (el.value.trim() === '') manual.delete(key); else manual.add(key);
                    }
                }
                validate(key);
                // Say what is wrong with the box being typed in, as it is typed.
                // (a lone sign or a trailing point is a number still being typed: no message yet)
                live.textContent = /^[+\-−]?\.?$|\.$/.test(el.value.trim()) ? '' : el.validationMessage;
            });

            el.addEventListener('blur', function () { validate(key); });

            el.addEventListener('change', function () {
                tidy(key);
                if (!NEAR.includes(key) || el.value.trim() === '') fillNear();
                validateAll();
                showFirstProblem();
            });
        });

        // The browser refuses to submit while a box is invalid: say what is wrong.
        root.addEventListener('invalid', showFirstProblem, true);

        validateAll();
    }

    window.initRxForm = initRxForm;
    document.querySelectorAll('[data-rx-form]').forEach(initRxForm);
})();
