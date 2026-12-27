/**
 * Account settings: previews the chosen restaurant logo before it is saved and refuses, with the page's
 * localized messages, a missing file, one the server would refuse for its type or size, or one the browser
 * cannot draw. The server checks the content again on save; this only saves a round trip. The input is
 * deliberately not `required`: the browser's own bubble would speak the browser's language, and the field
 * would be announced as invalid before anyone touched it.
 *
 * At rest the row offers "Replace logo" (the file input's label) and "Remove logo" (WAS-301). A previewed file
 * brings "Save logo" and "Cancel" in place of "Remove logo"; Cancel drops the file and the preview.
 */
(function () {
    'use strict';

    var form = document.getElementById('restaurantLogoUploadForm');
    var input = document.getElementById('restaurantLogoFile');
    var error = document.getElementById('restaurantLogoClientError');
    var mark = document.querySelector('.wasla-restaurant-logo-settings [data-restaurant-logo-mark]');
    var caption = document.querySelector('.wasla-restaurant-logo-settings [data-logo-preview-caption]');
    if (!form || !input || !error || !mark) return;

    var save = form.querySelector('[data-logo-save]');
    var cancel = form.querySelector('[data-logo-cancel]');
    var remove = form.querySelector('[data-logo-remove]');

    function setPending(pending) {
        if (save) save.hidden = !pending;
        if (cancel) cancel.hidden = !pending;
        if (remove) remove.hidden = pending;
    }

    var maxBytes = parseInt(form.dataset.maxBytes || '0', 10);
    var acceptedTypes = (form.dataset.acceptedTypes || '').split(',');
    var initialMarkup = mark.innerHTML;
    var initialClass = mark.className;
    var initialCaption = caption ? caption.textContent : '';
    var previewUrl = null;

    function setError(message) {
        error.textContent = message || '';
        error.hidden = !message;
        input.classList.toggle('is-invalid', !!message);
        input.setAttribute('aria-invalid', message ? 'true' : 'false');
    }

    function restorePreview() {
        if (previewUrl) {
            URL.revokeObjectURL(previewUrl);
            previewUrl = null;
        }
        mark.innerHTML = initialMarkup;
        mark.className = initialClass;
        if (caption) caption.textContent = initialCaption;
        setPending(false);
    }

    function validate(file) {
        if (!file) return '';
        if (acceptedTypes.indexOf(file.type) < 0) return form.dataset.messageUnsupported;
        if (maxBytes > 0 && file.size > maxBytes) return form.dataset.messageTooLarge;
        return '';
    }

    function showPreview(file) {
        restorePreview();
        previewUrl = URL.createObjectURL(file);
        var img = document.createElement('img');
        img.className = 'wasla-restaurant-logo-frame__image';
        img.alt = form.dataset.previewAlt || '';
        img.src = previewUrl;
        // A file the browser cannot draw is no logo: say so and keep the current state. A preview replaced or cancelled
        // meanwhile no longer counts.
        img.addEventListener('error', function () {
            if (img.parentNode !== mark) return;
            restorePreview();
            setError(form.dataset.messageInvalid);
        }, { once: true });
        mark.innerHTML = '';
        mark.appendChild(img);
        mark.classList.add('wasla-restaurant-logo-frame--logo');
        if (caption) caption.textContent = form.dataset.messagePreview || '';
        setPending(true);
    }

    if (cancel) {
        cancel.addEventListener('click', function () {
            input.value = '';
            setError('');
            restorePreview();
            input.focus();
        });
    }

    input.addEventListener('change', function () {
        var file = input.files && input.files[0];
        var message = validate(file);
        setError(message);
        if (!file || message) {
            restorePreview();
            return;
        }
        showPreview(file);
    });

    form.addEventListener('submit', function (event) {
        var file = input.files && input.files[0];
        var message = file ? validate(file) : form.dataset.messageRequired;
        if (message) {
            event.preventDefault();
            setError(message);
            input.focus();
        }
    });

    window.addEventListener('pagehide', function () {
        if (previewUrl) URL.revokeObjectURL(previewUrl);
    });
})();

/**
 * Account settings: removing the logo asks first, in the page's shared confirm dialog (WAS-301). Only "Remove logo"
 * in the dialog submits; Cancel, Escape and the backdrop send nothing. Without the dialog nothing is sent.
 */
(function () {
    'use strict';

    var form = document.getElementById('restaurantLogoRemoveForm');
    if (!form) return;
    var asking = false;

    form.addEventListener('submit', function (event) {
        event.preventDefault();
        if (asking) return;
        var trigger = event.submitter || document.querySelector('[data-logo-remove]');
        if (!window.WaslaConfirm || typeof window.WaslaConfirm.ask !== 'function') return;
        asking = true;
        window.WaslaConfirm.ask({
            title: form.dataset.confirmTitle,
            body: form.dataset.confirmBody,
            confirmLabel: form.dataset.confirmLabel,
            confirmClass: 'btn-danger',
            trigger: trigger
        }).then(function (confirmed) {
            asking = false;
            // form.submit() sends without another submit event, so this handler does not ask again.
            if (confirmed) form.submit();
        }, function () {
            asking = false;
        });
    });
})();

/**
 * Account settings: the logo background style. Picking an option restyles the light and dark Live Screen previews
 * at once by swapping their wasla-logo-bg--* class; the image is not requested again. Saving posts the option; the
 * server accepts only the four known values.
 */
(function () {
    'use strict';

    var form = document.getElementById('restaurantLogoBackgroundForm');
    if (!form) return;
    var prefix = 'wasla-logo-bg--';
    var targets = form.querySelectorAll('[data-logo-background-target]');

    function apply(token) {
        targets.forEach(function (target) {
            Array.prototype.slice.call(target.classList)
                .filter(function (name) { return name.indexOf(prefix) === 0; })
                .forEach(function (name) { target.classList.remove(name); });
            target.classList.add(prefix + token);
        });
    }

    form.addEventListener('change', function (event) {
        var radio = event.target;
        if (radio && radio.name === 'background' && radio.checked) apply(radio.value);
    });
})();
