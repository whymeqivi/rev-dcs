(function () {
    var logo = document.getElementById('loginFoxLogo');
    if (!logo) return;
    var svg = logo.querySelector('svg');
    if (!svg) return;

    function applyRandomColor() {
        var hue = Math.floor(Math.random() * 360);
        svg.style.stroke = 'hsl(' + hue + ', 78%, 60%)';
        logo.style.borderColor = 'hsla(' + hue + ', 78%, 60%, 0.38)';
        logo.style.backgroundColor = 'hsla(' + hue + ', 78%, 60%, 0.14)';
    }

    setInterval(applyRandomColor, 3500);
})();
