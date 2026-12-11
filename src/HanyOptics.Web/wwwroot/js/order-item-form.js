// Behaviour for the shared order-item fields (Views/Orders/_ItemFormFields.cshtml):
// which sections apply to the chosen item type, the barcode lookup, and the running total.
// Used by step 2 of the new-order wizard, by "add item to an existing order", and by the
// edit-item popup - where two copies of the fields are on the page at once.
//
// That last case is why nothing here looks anything up by element id. Every lookup is
// scoped to the container it was initialised with, via data-role attributes, so a second
// copy of the form cannot reach into the first one's inputs. Ids would collide the moment
// the popup opened, and the failure would be silent: the modal's controls would quietly
// drive the form underneath it.
(function () {
    function initItemForm(root) {
        if (!root || root.dataset.itemFormReady) return;
        root.dataset.itemFormReady = '1';

        const pick = role => root.querySelector('[data-role="' + role + '"]');

        const lookupFrameUrl = root.dataset.lookupFrameUrl;

        // The wrapper of the three item-type radio cards; the chosen type is its checked radio.
        const itemType = pick('itemType');
        const frameSection = pick('frameSection');
        const extFrameSection = pick('extFrameSection');
        const lensSection = pick('lensSection');
        const doctorSection = pick('doctorSection');
        const lensOrderSection = pick('lensOrderSection');
        const barcodeInput = pick('barcodeInput');
        const framePriceInput = pick('framePriceInput');
        const extFrameInput = pick('extFrameInput');
        const lensDescInput = pick('lensDescInput');
        const lensSellInput = pick('lensSellInput');
        const previewFrame = pick('previewFrame');
        const previewLens = pick('previewLens');
        const previewTotal = pick('previewTotal');
        // «كل عين نوع مختلف»: the second (left) box exists only while the box is ticked and the
        // item has lenses. Disabled it posts nothing, so the server never sees a stale left type.
        const lensPerEye = pick('lensPerEye');
        const lensLeftBox = pick('lensLeftBox');
        const lensDescLeftInput = pick('lensDescLeftInput');
        const lensDescLabel = pick('lensDescLabel');

        if (!itemType) return;

        const currentType = () => {
            const checked = itemType.querySelector('input[type="radio"]:checked');
            return checked ? checked.value : 'FrameLenses';
        };

        function syncPerEye() {
            if (!lensPerEye || !lensLeftBox || !lensDescLeftInput) return;
            const hasLens = currentType() !== 'FrameOnly';
            const on = hasLens && lensPerEye.checked;
            lensPerEye.disabled = !hasLens;
            lensLeftBox.style.display = on ? '' : 'none';
            lensDescLeftInput.disabled = !on;
            lensDescLeftInput.required = on;
            if (lensDescLabel) lensDescLabel.textContent = on ? 'اليمين' : 'وصف العدسات';
        }
        if (lensPerEye) lensPerEye.addEventListener('change', syncPerEye);

        function fmt(n) {
            return Number(n || 0).toLocaleString('ar-EG') + ' ج';
        }

        function updateTotal() {
            const f = currentType() === 'LensesReplace' ? 0 : (+framePriceInput.value || 0);
            const l = currentType() === 'FrameOnly' ? 0 : (+lensSellInput.value || 0);
            previewFrame.textContent = fmt(f);
            previewLens.textContent = fmt(l);
            previewTotal.textContent = fmt(f + l);
        }

        function onItemTypeChange() {
            const t = currentType();
            const showFrame = (t === 'FrameLenses' || t === 'FrameOnly');
            const showExtFrame = (t === 'LensesReplace');
            const showLens = (t !== 'FrameOnly');

            frameSection.style.display = showFrame ? 'block' : 'none';
            extFrameSection.style.display = showExtFrame ? 'block' : 'none';
            lensSection.style.display = showLens ? 'block' : 'none';
            doctorSection.style.display = showLens ? 'block' : 'none';
            if (lensOrderSection) lensOrderSection.style.display = showLens ? 'block' : 'none';
            // A frame-only item has no prescription. Disabled boxes post nothing and are
            // skipped by the browser's validation, so values typed before the type was
            // switched can neither be saved nor block the submit from a hidden section.
            doctorSection.querySelectorAll('input, select').forEach(i => { i.disabled = !showLens; });

            barcodeInput.required = showFrame;
            framePriceInput.required = showFrame;
            // The customer's own frame is only ever a free-text note - never required.
            extFrameInput.required = false;
            lensDescInput.required = showLens;
            lensSellInput.required = showLens;
            syncPerEye();

            updateTotal();
        }

        itemType.addEventListener('change', onItemTypeChange);
        framePriceInput.addEventListener('input', updateTotal);
        lensSellInput.addEventListener('input', updateTotal);
        onItemTypeChange();

        const extFrameContent = pick('extFrameContent');
        const extFrameToggle = pick('extFrameToggleBtn');

        // The chevron is drawn in the markup and turned by CSS from aria-expanded.
        extFrameToggle.addEventListener('click', function () {
            const open = extFrameContent.classList.toggle('open');
            extFrameToggle.setAttribute('aria-expanded', open);
        });

        // Don't hide a note that's already been written (validation re-render, or an item
        // opened for editing) behind a collapsed toggle.
        if (extFrameInput.value.trim()) {
            extFrameContent.classList.add('open');
            extFrameToggle.setAttribute('aria-expanded', 'true');
        }

        // The prescription is always open - the counter fills it on almost every order. The
        // type of glasses is only required once a figure has been typed (the server and the
        // database refuse a prescription without one), so the note beside it shows then.
        const lensUse = pick('lensUse');
        const lensUseNeed = pick('lensUseNeed');
        const supplierNeed = pick('lensSupplierNeed');
        const lensStatusBox = pick('lensOrderStatus');
        const rxBoxes = Array.from(root.querySelectorAll('[data-rx]'));
        // The same rule the server and the database apply: with a prescription the type of
        // glasses and the company are needed unless the lenses come from stock; a company is
        // always needed for lenses already ordered by phone.
        function syncLensNeeds() {
            const any = rxBoxes.some(i => i.value.trim() !== '');
            const status = lensStatusBox ? lensStatusBox.value : 'order';
            const needUse = any && status !== 'stock';
            const needSupplier = (any && status !== 'stock') || status === 'phone';
            if (lensUse) lensUse.required = needUse;
            if (lensUseNeed) lensUseNeed.hidden = !(needUse && lensUse && lensUse.value === '');
            if (supplierNeed) supplierNeed.hidden = !needSupplier;
        }
        rxBoxes.forEach(i => { i.addEventListener('input', syncLensNeeds); i.addEventListener('change', syncLensNeeds); });
        if (lensUse) lensUse.addEventListener('change', syncLensNeeds);
        if (lensStatusBox) lensStatusBox.addEventListener('change', syncLensNeeds);
        syncLensNeeds();

        // The type of glasses follows the figures, so the counter does not have to pick it:
        // only far figures -> مسافات, only near figures -> قراءة, both rows -> nothing is chosen
        // (the counter picks; far + ADD fills the near row, and that could be multifocal).
        // ملتي فوكال is never chosen here, and a type picked by hand is never changed. The same
        // rule is PrescriptionInput.SuggestedLensUse on the server (used by «كشف الفاتورة»).
        // ADD and PD do not count. A box holding only a sign ("+") has no figure yet.
        const farKeys = ['rs', 'rc', 'ra', 'ls', 'lc', 'la'];
        const nearKeys = ['rns', 'rnc', 'rna', 'lns', 'lnc', 'lna'];
        const hasFigure = keys => rxBoxes.some(el => keys.includes(el.dataset.rx) && /[0-9٠-٩۰-۹]/.test(el.value));
        function autoLensUse() {
            if (!lensUse || lensUse.dataset.userPicked) return;
            // A frame-only item has no prescription (its boxes are disabled): nothing to follow.
            if (rxBoxes.length === 0 || rxBoxes[0].disabled) return;
            const far = hasFigure(farKeys);
            const near = hasFigure(nearKeys);
            lensUse.value = (far && !near) ? 'distance' : (near && !far) ? 'reading' : '';
            syncLensNeeds();
        }
        if (lensUse) {
            // A type already there when the form opens (editing an item, a refused post) or one
            // chosen by the user is theirs. Choosing «— اختار —» hands it back to automatic.
            if (lensUse.value) lensUse.dataset.userPicked = '1';
            lensUse.addEventListener('change', e => {
                if (!e.isTrusted) return;
                if (lensUse.value) lensUse.dataset.userPicked = '1';
                else {
                    delete lensUse.dataset.userPicked;
                    autoLensUse();
                }
            });
            // Later, so the near row that rx-form.js fills on 'change' is already filled.
            const autoLater = () => setTimeout(autoLensUse, 0);
            rxBoxes.forEach(i => { i.addEventListener('input', autoLater); i.addEventListener('change', autoLater); });
            // Frame-only turned into lenses with figures still in the boxes.
            itemType.addEventListener('change', autoLensUse);
        }

        // With no prescription on the invoice yet the boxes start closed: «إضافة كشف» opens them.
        const rxSection = pick('rxSection');
        const rxOpenBox = pick('rxOpenBox');
        const rxOpenBtn = pick('rxOpenBtn');
        if (rxSection && rxOpenBtn) {
            rxOpenBtn.addEventListener('click', function () {
                rxSection.hidden = false;
                if (rxOpenBox) rxOpenBox.hidden = true;
                const first = rxSection.querySelector('[data-rx]');
                if (first) first.focus();
            });
        }

        // «نفس كشف الفاتورة»: the invoice has one prescription and the item takes it. The boxes
        // (kept hidden on the form) show its figures and cannot be typed in; the server copies
        // the figures again, so this is only what the counter sees.
        const sameRx = pick('sameRx');
        const rxContainer = root.querySelector('[data-rx-form]');
        if (sameRx && rxContainer && rxContainer.dataset.rxOrig) {
            let orig = {};
            try { orig = JSON.parse(rxContainer.dataset.rxOrig); } catch (e) { orig = {}; }
            const applySame = function (focusFirst) {
                if (sameRx.checked) {
                    rxBoxes.forEach(el => {
                        el.value = orig[el.dataset.rx] || '';
                        el.readOnly = true;
                        el.setCustomValidity('');
                        el.classList.remove('input-error');
                    });
                    rxContainer.classList.add('rx-locked');
                    // The boxes were filled without events: rx-form.js forgets its notes and kept rows.
                    rxContainer.dispatchEvent(new Event('rx-reset'));
                    const message = rxContainer.querySelector('[data-rx-message]');
                    if (message) message.textContent = '';
                } else {
                    rxBoxes.forEach(el => { el.readOnly = false; });
                    rxContainer.classList.remove('rx-locked');
                    if (focusFirst && rxBoxes.length) rxBoxes[0].focus();
                }
                syncLensNeeds();
            };
            sameRx.addEventListener('change', () => applySame(true));
            applySame(false);
        }

        // At start-up too: a new item that takes the invoice's prescription (boxes just filled
        // above) gets its type from those figures. Does nothing when a type is already there.
        autoLensUse();

         // Frame details come from what staff typed on Add frame, so they go in as text,
        // never as HTML: a brand saved as "<img ...>" must show as those characters, not
        // run as code in the browser of whoever looks the frame up.
        function metaLine(label, value, bold) {
            const line = document.createElement('span');
            if (label) line.append(label);
            const holder = bold ? line.appendChild(document.createElement('b')) : line;
            holder.append(String(value ?? ''));
            return line;
        }

        function lookupFrame() {
            const barcode = barcodeInput.value.trim();
            const resultBox = pick('frameResult');
            const errorBox = pick('frameError');
            resultBox.classList.remove('show');
            errorBox.classList.remove('show');

            if (!barcode) return;

            fetch(lookupFrameUrl + '?barcode=' + encodeURIComponent(barcode))
                .then(r => r.json())
                .then(data => {
                    if (data.found) {
                       pick('frameMeta').replaceChildren(
                            metaLine(null, (data.brand || '') + ' ' + (data.modelName || ''), true),
                            metaLine(null, (data.color || '') + ' — ' + (data.size || '')),
                            metaLine('السعر: ', fmt(data.sellPrice), true),
                            metaLine('المتاح: ', data.qtyAvailable, true)
                        );
                        resultBox.classList.add('show');
                        framePriceInput.value = data.sellPrice;
                        updateTotal();
                    } else {
                        errorBox.textContent = data.message || 'الإطار غير موجود';
                        errorBox.classList.add('show');
                    }
                });
        }

        // The prescription boxes are wired by rx-form.js; this covers a copy that arrived
        // after page load (the edit-item popup), which that script's own start-up missed.
        if (window.initRxForm) root.querySelectorAll('[data-rx-form]').forEach(window.initRxForm);

        // The lens order choice: the company and the eye only mean something when the lenses
        // are ordered, so they are shown for «تُطلب» and «طُلبت هاتفيًا» and hidden for
        // «من المخزن».
        const lensStatus = pick('lensOrderStatus');
        const supplierBox = pick('lensSupplierBox');
        const eyesBox = pick('lensEyesBox');
        const supplier = pick('lensSupplier');
        if (lensStatus && supplierBox && eyesBox) {
            const syncLensOrder = () => {
                const show = lensStatus.value === 'stock' ? 'none' : '';
                supplierBox.style.display = show;
                eyesBox.style.display = show;
            };
            lensStatus.addEventListener('change', syncLensOrder);
            syncLensOrder();
        }

        // Choosing a lens type picks the company it was last ordered from. Only a company the
        // user has not chosen themselves is filled in: one that is already there when the form
        // opens (editing, or a refused post) or one picked by hand is left alone. A company the
        // script filled in is marked (autoPicked) so it can be taken back when the type changes
        // to one that has no company - otherwise the old type's company would stay on the new one.
        if (supplier && lensDescInput && lensDescInput.dataset.suggestUrl) {
            if (supplier.value) supplier.dataset.userPicked = '1';
            supplier.addEventListener('change', e => {
                if (!e.isTrusted) return;
                supplier.dataset.userPicked = '1';
                delete supplier.dataset.autoPicked;
            });
            const clearAutoPicked = () => {
                if (!supplier.dataset.autoPicked) return;
                supplier.value = '';
                delete supplier.dataset.autoPicked;
                delete supplier.dataset.autoFor;
            };
            let asked = 0;
            lensDescInput.addEventListener('change', function () {
                if (supplier.dataset.userPicked) return;
                const text = lensDescInput.value.trim();
                // The company was filled in for exactly this type (a stray space, or the same text
                // typed again): nothing changed, so leave it - and do not ask again.
                if (supplier.dataset.autoPicked && text === supplier.dataset.autoFor) return;
                const mine = ++asked;      // also cancels an answer still on its way
                // The company the script filled in belongs to the OLD type: take it back at once,
                // before asking. If the answer is slow or the request fails, the box stays empty
                // (the server then asks for a company) instead of saving the old type's company.
                clearAutoPicked();
                if (!text) return;
                fetch(lensDescInput.dataset.suggestUrl + '?description=' + encodeURIComponent(text))
                    .then(r => r.ok ? r.json() : null)
                    .then(data => {
                        // Only the latest question, and only while the box still holds the text asked.
                        if (mine !== asked || lensDescInput.value.trim() !== text || supplier.dataset.userPicked) return;
                        const id = data && data.supplierId ? String(data.supplierId) : '';
                        if (id && Array.from(supplier.options).some(o => o.value === id)) {
                            supplier.value = id;
                            supplier.dataset.autoPicked = '1';
                            supplier.dataset.autoFor = text;
                        }
                    })
                    .catch(() => { /* a missing suggestion is not an error */ });
            });
        }

        pick('searchFrameBtn').addEventListener('click', lookupFrame);

        // A USB barcode scanner is just a keyboard: it types the code and then sends Enter.
        // Inside a form that Enter submits the whole thing, so scanning a frame used to post
        // the item half-filled instead of looking it up - the one thing the scanner is for.
        // Swallowing Enter here turns the scan into a search, which is what the shop
        // actually does: point, beep, frame details appear.
        barcodeInput.addEventListener('keydown', function (e) {
            if (e.key !== 'Enter') return;
            e.preventDefault();
            lookupFrame();
        });
    }

    // Exposed so a copy of the fields injected into a popup after page load can be wired
    // up too - the popup calls this once its HTML is in place.
    window.initItemForm = initItemForm;

    document.querySelectorAll('[data-item-form]').forEach(initItemForm);
})();
