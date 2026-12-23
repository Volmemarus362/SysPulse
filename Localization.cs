using System.Globalization;

namespace SysPulse;

/// <summary>Локализация интерфейса: русский (исходные строки), английский и упрощённый китайский.</summary>
public static class Loc
{
    public static string Language { get; private set; } = "ru";
    public static event Action? Changed;

    public static readonly (string Id, string Caption)[] Languages =
    {
        ("ru", "RU"), ("en", "EN"), ("zh", "中文"),
    };

    public static void SetLanguage(string? language)
    {
        string normalized = Normalize(language);
        if (normalized == Language) return;
        Language = normalized;
        Changed?.Invoke();
    }

    public static string Normalize(string? language) => language?.Trim().ToLowerInvariant() switch
    {
        "en" => "en",
        "zh" or "cn" or "zh-cn" => "zh",
        _ => "ru",
    };

    public static string T(string text)
    {
        if (string.IsNullOrEmpty(text) || Language == "ru") return text;
        string lang = Language;
        if (Map.TryGetValue(text, out var pair)) return lang == "zh" ? pair.Zh : pair.En;
        // Числовые подписи вроде «3200 MT/s · 2×16 ГБ · 2 канала» и «8 ПОТОКОВ · %».
        string result = text;
        if (lang == "zh")
        {
            result = result.Replace(" ГБ", " GB").Replace(" Вт", " W").Replace(" МГц", " MHz")
                .Replace("кулер ", "风扇 ").Replace("каналов", "通道").Replace("канала", "通道").Replace("канал", "通道")
                .Replace("ПОТОКОВ", "线程").Replace("потоков", "线程").Replace("занято ", "已用 ");
        }
        else
        {
            result = result.Replace(" ГБ", " GB").Replace(" Вт", " W").Replace(" МГц", " MHz")
                .Replace("кулер ", "fan ").Replace("каналов", "channels").Replace("канала", "channels").Replace("канал", "channel")
                .Replace("ПОТОКОВ", "THREADS").Replace("потоков", "threads").Replace("занято ", "used ");
        }
        return result;
    }

    public static string Format(string key, params object[] args) => string.Format(CultureInfo.InvariantCulture, T(key), args);

    private static readonly Dictionary<string, (string En, string Zh)> Map = new()
    {
        // ── Темы: названия подписей и описания ──
        ["СИСТЕМНЫЙ ПУЛЬС"] = ("SYSTEM PULSE", "系统脉搏"),
        ["СИСТЕМНЫЙ МОНИТОР"] = ("SYSTEM MONITOR", "系统监控"),
        ["Тёмный минимализм · неоновый циан"] = ("Dark minimalism · neon cyan", "深色极简 · 霓虹青"),
        ["Угольно-чёрный · холодное серебро"] = ("Charcoal black · cold silver", "炭黑 · 冷银"),
        ["Киберпанк · фиолет и розовый неон"] = ("Cyberpunk · violet and pink neon", "赛博朋克 · 紫粉霓虹"),
        ["Светлая · тёплый фон и индиго"] = ("Light · warm background and indigo", "浅色 · 暖色背景与靛蓝"),
        ["Глубокий синий · кольцевые шкалы"] = ("Deep blue · ring gauges", "深蓝 · 环形仪表"),
        ["Горизонтальный пульт · шкалы со стрелками"] = ("Horizontal console · needle gauges", "横向仪表台 · 指针刻度"),
        ["Горизонтальный · холодное серебро"] = ("Horizontal · cold silver", "横向 · 冷银"),
        ["Горизонтальный · закатный янтарь"] = ("Horizontal · sunset amber", "横向 · 落日琥珀"),

        // ── Показатели ──
        ["Загрузка ГП"] = ("GPU load", "显卡负载"),
        ["Насколько занят графический процессор"] = ("How busy the graphics processor is", "图形处理器的占用程度"),
        ["Температура ГП"] = ("GPU temperature", "显卡温度"),
        ["Температура GPU Hotspot"] = ("GPU Hotspot temperature", "显卡热点温度"),
        ["Горячая точка видеокарты · только если датчик поддерживается"] = ("Graphics card hotspot · shown only when the sensor is supported", "显卡热点 · 仅当传感器支持时显示"),
        ["Температура ядра видеокарты"] = ("Temperature of the graphics processor die", "显卡核心温度"),
        ["Видеопамять"] = ("VRAM usage", "显存占用"),
        ["Занято и всего видеопамяти"] = ("Used and total video memory", "已用与总显存"),
        ["Питание ГП"] = ("GPU power", "显卡功耗"),
        ["Текущее энергопотребление видеокарты"] = ("Current graphics card power draw", "显卡当前功耗"),
        ["Загрузка ЦП"] = ("CPU load", "处理器负载"),
        ["Суммарная загрузка процессора"] = ("Total processor usage", "处理器总占用率"),
        ["Температура ЦП"] = ("CPU temperature", "处理器温度"),
        ["Температура процессора: пакет (Tctl/Tdie)"] = ("Processor package temperature (Tctl/Tdie)", "处理器封装温度 (Tctl/Tdie)"),
        ["Загрузка по ядрам"] = ("Per-core load", "各核心负载"),
        ["Мини-диаграммы для каждого из 16 потоков"] = ("Mini charts for each of the 16 threads", "每个线程的迷你图表（16 线程）"),
        ["Загрузка ОЗУ"] = ("RAM usage", "内存占用"),
        ["Занято и всего оперативной памяти"] = ("Used and total system memory", "已用与总内存"),
        ["Скорость ОЗУ"] = ("RAM speed", "内存速度"),
        ["Частота и конфигурация модулей памяти"] = ("Memory frequency and module configuration", "内存频率与模块配置"),
        ["FPS в игре"] = ("In-game FPS", "游戏帧率"),
        ["Кадры в секунду активной игры"] = ("Frames per second of the active game", "当前游戏的每秒帧数"),
        ["FPS В ИГРЕ"] = ("IN-GAME FPS", "游戏帧率"),
        ["Температура SSD"] = ("SSD temperature", "固态硬盘温度"),
        ["Температура каждого накопителя"] = ("Temperature of each drive", "每个磁盘的温度"),
        ["Загрузка SSD"] = ("SSD activity", "固态硬盘活动"),
        ["Активность каждого накопителя в процентах"] = ("Each drive's activity percentage", "每个磁盘的活动百分比"),
        ["Температура мат. платы"] = ("Motherboard temperature", "主板温度"),
        ["Датчик материнской платы"] = ("Motherboard sensor", "主板传感器"),
        ["Видеокарта"] = ("Graphics card", "显卡"),
        ["Активное приложение"] = ("Active application", "当前应用"),

        // ── Статусы и единицы ──
        ["помощник не запущен"] = ("helper not running", "传感器助手未启动"),
        ["нужен помощник"] = ("helper required", "需要助手"),
        ["нет активной игры"] = ("no active game", "没有正在运行的游戏"),
        ["нет датчика ЦП"] = ("no CPU sensor", "无处理器传感器"),
        ["нет датчика"] = ("no sensor", "无传感器"),
        ["нет данных"] = ("no data", "无数据"),
        ["ошибка захвата FPS"] = ("FPS capture error", "FPS 采集错误"),
        ["PresentMon не найден"] = ("PresentMon not found", "未找到 PresentMon"),
        ["н/д"] = ("n/a", "无"),
        ["Нет выбранных показателей"] = ("No metrics selected", "未选择任何指标"),
        ["Включите нужные в настройках — Ctrl+Alt+S"] = ("Enable the ones you need in settings — Ctrl+Alt+S", "请在设置中启用所需指标 — Ctrl+Alt+S"),
        ["Откройте настройки (Ctrl+Alt+S) и отметьте нужные датчики."] = ("Open settings (Ctrl+Alt+S) and select the sensors you need.", "打开设置 (Ctrl+Alt+S) 并选择所需传感器。"),
        ["Накопители не найдены"] = ("No drives found", "未找到磁盘"),
        ["Нет данных о накопителях"] = ("No drive data", "暂无磁盘数据"),
        ["Процессор"] = ("Processor", "处理器"),

        // ── Карточки / Aurora / Horizon ──
        ["Температура"] = ("Temperature", "温度"),
        ["ТЕМПЕРАТУРА GPU"] = ("GPU TEMPERATURE", "显卡温度"),
        ["ЗАГРУЗКА GPU"] = ("GPU LOAD", "显卡负载"),
        ["ЗАГРУЗКА CPU"] = ("CPU LOAD", "处理器负载"),
        ["ТЕМП. CPU"] = ("CPU TEMP", "处理器温度"),
        ["Темп. CPU"] = ("CPU temp", "处理器温度"),
        ["Загрузка GPU"] = ("GPU load", "显卡负载"),
        ["Загрузка CPU"] = ("CPU load", "处理器负载"),
        ["Температура GPU"] = ("GPU temperature", "显卡温度"),
        ["Оперативная память"] = ("System memory", "内存"),
        ["ЗАНЯТО ОЗУ"] = ("RAM USED", "内存占用"),
        ["Занято ОЗУ"] = ("RAM used", "内存占用"),
        ["Скорость памяти"] = ("Memory speed", "内存速度"),
        ["СКОРОСТЬ ОЗУ"] = ("RAM SPEED", "内存速度"),
        ["Скорость ОЗУ"] = ("RAM speed", "内存速度"),
        ["ВИДЕОПАМЯТЬ"] = ("VRAM", "显存"),
        ["Видеопамять"] = ("VRAM", "显存"),
        ["Питание GPU"] = ("GPU power", "显卡功耗"),
        ["ПИТАНИЕ GPU"] = ("GPU POWER", "显卡功耗"),
        ["энергопотребление"] = ("power draw", "功耗"),
        ["Накопители"] = ("Storage", "存储设备"),
        ["НАКОПИТЕЛИ · SSD"] = ("STORAGE · SSD", "存储设备 · SSD"),
        ["Накопители · SSD"] = ("Storage · SSD", "存储设备 · SSD"),
        ["АКТИВНОСТЬ И ТЕМПЕРАТУРА"] = ("ACTIVITY & TEMPERATURE", "活动与温度"),
        ["Загрузка по ядрам"] = ("Per-core load", "各核心负载"),
        ["ЗАГРУЗКА ПО ЯДРАМ"] = ("PER-CORE LOAD", "各核心负载"),
        ["Материнская плата"] = ("Motherboard", "主板"),
        ["ТЕМП. ПЛАТЫ"] = ("MOBO TEMP", "主板温度"),
        ["Темп. платы"] = ("Mobo temp", "主板温度"),
        ["датчик платы"] = ("board sensor", "主板传感器"),
        ["Датчик материнской платы"] = ("Motherboard sensor", "主板传感器"),
        ["оперативная память"] = ("system memory", "内存"),
        ["{s.CpuCores.Length} ПОТОКОВ"] = ("{0} THREADS", "{0} 线程"),
        ["{n} ПОТОКОВ · %"] = ("{0} THREADS · %", "{0} 线程 · %"),

        // ── Настройки ──
        ["SysPulse — Настройки"] = ("SysPulse — Settings", "SysPulse — 设置"),
        ["Настройки SysPulse"] = ("SysPulse Settings", "SysPulse 设置"),
        ["Изменения применяются сразу — виджет обновляется на лету"] = ("Changes apply instantly — the widget updates live", "更改立即生效 — 小组件实时更新"),
        ["Закрыть (Esc)"] = ("Close (Esc)", "关闭 (Esc)"),
        ["ПОКАЗАТЕЛИ"] = ("METRICS", "指标"),
        ["галочка — показывать · стрелки — порядок"] = ("check to show · arrows reorder", "勾选显示 · 箭头排序"),
        ["ФОРМАТ ОТОБРАЖЕНИЯ"] = ("DISPLAY FORMAT", "显示格式"),
        ["▥  Вертикальный · карточки"] = ("▥  Vertical · cards", "▥  纵向 · 卡片"),
        ["▤  Горизонтальный · стрелки"] = ("▤  Horizontal · needles", "▤  横向 · 指针"),
        ["Компактные карточки с графиками и полосками"] = ("Compact cards with charts and bars", "带图表和进度条的紧凑卡片"),
        ["Широкое табло с аналоговыми шкалами и стрелками"] = ("Wide dashboard with analog gauges and needles", "带模拟刻度和指针的宽幅面板"),
        ["ДИЗАЙН · ВЕРТИКАЛЬНЫЙ"] = ("DESIGN · VERTICAL", "设计 · 纵向"),
        ["ДИЗАЙН · ГОРИЗОНТАЛЬНЫЙ"] = ("DESIGN · HORIZONTAL", "设计 · 横向"),
        ["МАСШТАБ ВИДЖЕТА"] = ("WIDGET SCALE", "小组件缩放"),
        ["МАСШТАБ ГОРИЗОНТАЛЬНОЙ ПАНЕЛИ"] = ("HORIZONTAL LAYOUT SCALE", "横向面板缩放"),
        ["Размер виджета. Также меняется колесом мыши с зажатым Ctrl над виджетом"] = ("Base widget size. Ctrl + mouse wheel over the widget also changes it", "小组件基准大小。也可在小组件上按住 Ctrl 滚动鼠标滚轮调整"),
        ["60–200% · Ctrl + колесо мыши над виджетом или уголок справа внизу"] = ("60–200% base size · then drag any edge freely; Ctrl + wheel over the widget", "60–200% 基准大小 · 之后可自由拖动任意边缘；Ctrl + 滚轮"),
        ["60–200% · без сжатия текста · Ctrl + колесо или уголок справа внизу"] = ("60–200% base size · tiles adapt to any width and height; drag any edge freely", "60–200% 基准大小 · 磁贴自适应宽高；可自由拖动任意边缘"),
        ["Ширина горизонтальной панели. При уменьшении плитки переносятся на новые строки, текст и шкалы не сжимаются."] = ("Base dashboard size. Tiles rearrange and fill the window at any size you drag.", "横向面板基准大小。拖动到任意尺寸时，磁贴会重新排版并填满窗口。"),
        ["ФОН ВИДЖЕТА"] = ("WIDGET BACKGROUND", "小组件背景"),
        ["ПОВЕДЕНИЕ"] = ("BEHAVIOR", "行为"),
        ["Поверх всех окон"] = ("Always on top", "始终置顶"),
        ["Показывать часы в шапке виджета"] = ("Show the clock in the widget header", "在小组件标题栏显示时钟"),
        ["Клик-сквозь  (Ctrl+Alt+L)"] = ("Click-through  (Ctrl+Alt+L)", "鼠标穿透  (Ctrl+Alt+L)"),
        ["Компактная полоска: FPS · ГП · ЦП"] = ("Compact strip: FPS · GPU · CPU", "紧凑条：FPS · 显卡 · 处理器"),
        ["Скрывает всё, кроме названия и трёх главных показателей. Повторное нажатие на кнопку рядом с LIVE разворачивает виджет"] = ("Leaves only the title and three main metrics. Click the chevron button in the header to expand.", "仅保留标题和三个主要指标。点击标题栏中的箭头按钮展开。"),
        ["Автозапуск при входе в Windows"] = ("Launch at Windows startup", "Windows 启动时运行"),
        ["Создать ярлык на рабочем столе"] = ("Create desktop shortcut", "创建桌面快捷方式"),
        ["Создаст ярлык SysPulse на рабочем столе текущего пользователя"] = ("Creates a SysPulse shortcut on the current user's desktop", "为当前用户在桌面上创建 SysPulse 快捷方式"),
        ["Ярлык создан на рабочем столе"] = ("Desktop shortcut created", "桌面快捷方式已创建"),
        ["Ярлык создан"] = ("Shortcut created", "快捷方式已创建"),
        ["Ярлык SysPulse создан на рабочем столе."] = ("The SysPulse shortcut is now on your desktop.", "SysPulse 快捷方式已放置在桌面上。"),
        ["Не удалось создать ярлык"] = ("Could not create the shortcut", "无法创建快捷方式"),
        ["Не удалось создать ярлык: "] = ("Could not create the shortcut: ", "无法创建快捷方式："),
        ["ПОМОЩНИК ДАТЧИКОВ"] = ("SENSOR HELPER", "传感器助手"),
        ["Это сам SysPulse, запущенный отдельно с правами администратора. Без этих прав Windows не отдаёт температуру процессора, платы и SSD, а также FPS в играх. Нажмите кнопку — подтвердите запрос UAC, и показатели появятся."] = ("SysPulse runs a separate elevated helper. Without administrator rights Windows does not expose CPU, motherboard and SSD temperatures or in-game FPS. Press the button and confirm UAC.", "这是以管理员身份单独运行的 SysPulse 助手。没有这些权限，Windows 不会提供处理器、主板和 SSD 温度以及游戏 FPS。点击按钮并确认 UAC 即可。"),
        ["Запустить с правами администратора"] = ("Start as administrator", "以管理员身份启动"),
        ["Остановить помощника"] = ("Stop helper", "停止助手"),
        ["Помощник не запущен"] = ("Helper is not running", "助手未运行"),
        ["Помощник выключен"] = ("Helper is off", "助手已关闭"),
        ["Помощник активен: температуры ЦП, платы и FPS"] = ("Helper active: CPU, board temperatures and FPS", "助手已启用：处理器、主板温度和 FPS"),
        ["Запуск помощника…"] = ("Starting helper…", "正在启动助手…"),
        ["Запуск…"] = ("Starting…", "正在启动…"),
        ["Останавливаю…"] = ("Stopping…", "正在停止…"),
        ["Переместить выше"] = ("Move up one step", "上移一位"),
        ["Переместить ниже"] = ("Move down one step", "下移一位"),
        ["Переместить в начало списка"] = ("Move to the top of the list", "移到列表顶部"),
        ["Переместить в конец списка"] = ("Move to the bottom of the list", "移到列表底部"),
        ["В начало"] = ("To top", "到顶部"),
        ["В конец"] = ("To bottom", "到底部"),
        ["Выше"] = ("Up", "上移"),
        ["Ниже"] = ("Down", "下移"),
        ["Клик-сквозь · Ctrl+Alt+L"] = ("Click-through · Ctrl+Alt+L", "鼠标穿透 · Ctrl+Alt+L"),
        ["Не удалось изменить автозапуск:\n"] = ("Could not change auto-start:\n", "无法更改自动启动：\n"),
        ["Автозапуск не изменён"] = ("Auto-start was not changed", "自动启动未更改"),
        ["Не удалось определить путь к SysPulse.exe."] = ("Could not determine the path to SysPulse.exe.", "无法确定 SysPulse.exe 的路径。"),
        ["SysPulse — системный монитор"] = ("SysPulse — system monitor", "SysPulse — 系统监视器"),
        ["SysPulse запущен"] = ("SysPulse is running", "SysPulse 已启动"),
        ["Настройки — Ctrl+Alt+S или правый клик по виджету."] = ("Settings — Ctrl+Alt+S or right-click the widget.", "设置 — Ctrl+Alt+S 或右键点击小组件。"),
        ["Настройки…\tCtrl+Alt+S"] = ("Settings…\tCtrl+Alt+S", "设置…\tCtrl+Alt+S"),
        ["Клик-сквозь\tCtrl+Alt+L"] = ("Click-through\tCtrl+Alt+L", "鼠标穿透\tCtrl+Alt+L"),
        ["Автозапуск с Windows"] = ("Launch with Windows", "随 Windows 启动"),
        ["Выход"] = ("Exit", "退出"),
        ["Показать виджет"] = ("Show widget", "显示小组件"),
        ["Скрыть в язычок"] = ("Hide to top tab", "隐藏到顶部标签"),
        ["Вернуть из язычка"] = ("Restore from top tab", "从顶部标签恢复"),
        ["Компактная полоска"] = ("Compact strip", "紧凑条"),
        ["Температуры ГП и ЦП в компактной полоске"] = ("GPU and CPU temperatures in the compact strip", "紧凑条中显示显卡和处理器温度"),
        ["Оставляет название и краткую сводку. Стрелка в заголовке разворачивает виджет обратно"] = ("Leaves the title and a short summary. Click the chevron in the header to expand the widget.", "仅保留标题和简要摘要。点击标题栏中的箭头展开小组件。"),
        ["Язычок у верхнего края: полностью прятать виджет"] = ("Top-edge tab: hide the widget completely", "顶部边缘标签：完全隐藏小组件"),
        ["Маленькая вкладка остаётся на краю экрана. Нажмите на неё, чтобы вернуть виджет"] = ("A small tab stays at the edge of the screen. Click it to bring the widget back.", "屏幕边缘保留一个小标签。点击它即可恢复小组件。"),
        ["ЧАСТОТА ОБНОВЛЕНИЯ"] = ("UPDATE RATE", "刷新频率"),
        ["250 мс"] = ("250 ms", "250 毫秒"),
        ["500 мс"] = ("500 ms", "500 毫秒"),
        ["1 с"] = ("1 s", "1 秒"),
        ["2 с"] = ("2 s", "2 秒"),
        ["ГП, ЦП, ОЗУ и накопители. Меньше интервал — отзывчивее графики и выше нагрузка. FPS поступает от помощника примерно раз в секунду."] = ("GPU, CPU, RAM and drives. A shorter interval makes graphs more responsive but uses more resources. FPS arrives from the helper about once per second.", "显卡、处理器、内存和磁盘。间隔越短，图表响应越快，但资源占用越高。FPS 由助手约每秒更新一次。"),
        ["НАКОПИТЕЛИ · ЧТО ПОКАЗЫВАТЬ"] = ("DRIVES · WHICH TO SHOW", "磁盘 · 显示哪些"),
        ["Накопители не найдены или сведения ещё загружаются"] = ("No drives found or hardware information is still loading", "未找到磁盘，或硬件信息仍在加载"),
        ["Показывать этот накопитель в блоке SSD"] = ("Show this drive in the storage section", "在存储区域显示此磁盘"),
        ["Низкая задержка"] = ("Low latency", "低延迟"),
        ["Отзывчивый"] = ("Responsive", "响应灵敏"),
        ["Рекомендуется"] = ("Recommended", "推荐"),
        ["Экономия ресурсов"] = ("Resource saver", "节省资源"),
        ["МЫШЬ"] = ("MOUSE", "鼠标"),
        ["КЛАВИАТУРА"] = ("KEYBOARD", "键盘"),
        ["НАУШНИКИ"] = ("HEADPHONES", "耳机"),
        ["ГЕЙМПАД"] = ("GAMEPAD", "手柄"),
    };
}
