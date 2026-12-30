namespace Rowles.LeanCorpus.Analysis;

/// <summary>
/// Stop word lists for common languages.
/// </summary>
public static class StopWords
{
    /// <summary>
    /// Gets the classic 33-word English stop word list. This is the default used by
    /// <see cref="Analysis.Analysers.StandardAnalyser"/>.
    /// </summary>
    public static readonly IReadOnlyList<string> English = StopWordFilter.DefaultStopWords;

    /// <summary>
    /// Gets the extended English stop word list (~95 words) which covers prepositions,
    /// pronouns, modals, adverbs, and negation fragments in addition to the classic set.
    /// Pass this to <c>IndexWriterConfig.StopWords</c> to opt in to more
    /// aggressive stop word removal.
    /// </summary>
    public static readonly IReadOnlyList<string> EnglishExtended = StopWordFilter.ExtendedStopWords;

    /// <summary>Gets the built-in French stop word list.</summary>
    public static readonly IReadOnlyList<string> French =
    [
        "au", "aux", "avec", "ce", "ces", "dans", "de", "des", "du",
        "elle", "en", "est", "et", "eux", "il", "je", "la", "le", "les",
        "leur", "lui", "ma", "mais", "me", "même", "mes", "mon", "ne",
        "nos", "notre", "nous", "on", "ou", "par", "pas", "pour",
        "qu", "que", "qui", "sa", "se", "ses", "son", "sont", "sur", "ta",
        "te", "tes", "toi", "ton", "tu", "un", "une", "vos", "votre",
        "vous", "c", "d", "j", "l", "m", "n", "s", "t", "y"
    ];

    /// <summary>Gets the built-in German stop word list.</summary>
    /// <remarks>Includes the contracted prepositions <c>am</c>, <c>ans</c>, <c>aufs</c>, <c>beim</c>,
    /// <c>im</c>, <c>ins</c>, <c>vom</c>, <c>zum</c> and <c>zur</c>.</remarks>
    public static readonly IReadOnlyList<string> German =
    [
        "aber", "alle", "allem", "allen", "aller", "allerdings", "als",
        "also", "am", "an", "ans", "andere", "anderem", "anderen", "anderer",
        "anderes", "anderm", "andern", "anderr", "anders", "auch", "auf",
        "aufs", "aus", "bei", "beim", "bin", "bis", "bist", "da", "damit",
        "dann", "das", "dass", "dem", "den", "denn", "der", "des",
        "die", "dies", "diese", "diesem", "diesen", "dieser", "dieses",
        "doch", "dort", "du", "durch", "ein", "eine", "einem", "einen",
        "einer", "einige", "einigem", "einigen", "einiger", "einiges",
        "er", "es", "etwas", "euch", "euer", "eure", "eurem",
        "euren", "eurer", "für", "hat", "hatte", "hier", "hin",
        "hinter", "ich", "ihm", "ihn", "ihnen", "ihr", "ihre",
        "ihrem", "ihren", "ihrer", "im", "in", "ins", "ist", "jede",
        "jedem", "jeden", "jeder", "jedes", "jene", "jenem", "jenen",
        "jener", "jenes", "kann", "kein", "keine", "keinem", "keinen",
        "keiner", "man", "mein", "meine", "meinem", "meinen",
        "meiner", "mit", "muss", "nach", "nicht", "noch", "nun",
        "nur", "ob", "oder", "ohne", "sehr", "sein", "seine",
        "seinem", "seinen", "seiner", "sich", "sie", "sind", "so",
        "soll", "und", "uns", "unser", "unsere", "unserem", "unseren",
        "unserer", "über", "um", "vom", "von", "vor", "war", "was",
        "weil", "welch", "welche", "welchem", "welchen", "welcher",
        "welches", "wenn", "wer", "wie", "wieder", "will", "wir",
        "wird", "wo", "zu", "zum", "zur"
    ];

    /// <summary>Gets the built-in Spanish stop word list.</summary>
    public static readonly IReadOnlyList<string> Spanish =
    [
        "a", "al", "algo", "algunas", "algunos", "ante", "antes", "como",
        "con", "contra", "cual", "cuando", "de", "del", "desde", "donde",
        "durante", "e", "el", "ella", "ellas", "ellos", "en", "entre",
        "era", "eras", "erais", "eran", "eres", "es", "esa", "esas",
        "ese", "eso", "esos", "esta", "estas", "este", "esto", "estos",
        "fue", "fueron", "fui", "fuimos", "ha", "han", "has", "hasta",
        "hay", "he", "hemos", "her", "ho", "hoy", "hubo", "la", "las",
        "le", "les", "lo", "los", "me", "mi", "mis", "mucho", "muchos",
        "muy", "más", "mí", "mía", "mías", "mío", "míos", "nada", "ni",
        "no", "nos", "nosotras", "nosotros", "nuestra", "nuestras",
        "nuestro", "nuestros", "o", "os", "otra", "otras", "otro",
        "otros", "para", "pero", "poco", "por", "porque", "que", "quien",
        "quienes", "qué", "se", "sea", "seáis", "seamos", "sean", "seas",
        "ser", "serás", "será", "seré", "seréis", "seremos", "serán",
        "si", "sin", "sobre", "son", "su", "sus", "también", "tanto",
        "te", "tenéis", "tenemos", "tener", "tengo", "ti", "tiene",
        "tienen", "tienes", "todo", "todos", "tu", "tus", "tú", "un",
        "una", "uno", "unos", "vosotras", "vosotros", "vuestra",
        "vuestras", "vuestro", "vuestros", "y", "ya", "yo"
    ];

    /// <summary>Gets the built-in Italian stop word list.</summary>
    public static readonly IReadOnlyList<string> Italian =
    [
        "a", "adesso", "ai", "al", "alla", "allo", "allora", "altre",
        "altri", "altro", "anche", "ancora", "avere", "aveva", "avevano",
        "che", "chi", "ci", "col", "come", "con", "contro", "cui",
        "da", "dagli", "dai", "dal", "dalla", "dalle", "dallo", "degli",
        "dei", "del", "dell", "della", "delle", "dello", "dentro", "di",
        "dietro", "dopo", "dove", "due", "durante", "e", "ebbe", "ebbero",
        "ed", "era", "erano", "essere", "fa", "fare", "fin", "fino",
        "fra", "fu", "fui", "fummo", "fuori", "furono", "gli", "ha",
        "hai", "hanno", "ho", "i", "il", "in", "io", "l", "la", "le",
        "lei", "li", "lo", "loro", "lui", "ma", "mi", "mia", "mie",
        "miei", "mio", "nella", "nelle", "nello", "noi", "non", "nostro",
        "o", "ogni", "oltre", "per", "perché", "poi", "prima", "pure",
        "però", "qui", "questa", "queste", "questi", "quello", "quelli",
        "quella", "quello", "se", "sei", "siamo", "siete", "solo",
        "sono", "su", "sua", "sue", "sugli", "sui", "sul", "sulla",
        "sulle", "sullo", "suoi", "suo", "te", "ti", "tra", "tu", "tua",
        "tue", "tuoi", "tuo", "tutti", "tutto", "un", "una", "uno",
        "verso", "vi", "voi", "vostra", "vostre", "vostri", "vostro"
    ];

    /// <summary>Gets the built-in Portuguese stop word list.</summary>
    public static readonly IReadOnlyList<string> Portuguese =
    [
        "a", "ao", "aos", "aquela", "aquelas", "aquele", "aqueles",
        "aquilo", "as", "até", "com", "como", "da", "das", "de", "dela",
        "delas", "dele", "deles", "depois", "do", "dos", "e", "ela",
        "elas", "ele", "eles", "em", "entre", "era", "eram", "essa",
        "essas", "esse", "esses", "esta", "estas", "este", "estes",
        "eu", "foi", "fomos", "for", "foram", "fora", "há", "isso",
        "isto", "já", "lhe", "lhes", "lo", "mais", "mas", "me",
        "mesmo", "meu", "meus", "minha", "minhas", "muito", "na",
        "nas", "nem", "no", "nos", "nós", "nossa", "nossas", "nosso",
        "nossos", "num", "numa", "o", "os", "ou", "para", "pela",
        "pelas", "pelo", "pelos", "por", "qual", "quando", "que",
        "quem", "se", "sem", "ser", "seu", "seus", "só", "sua",
        "suas", "também", "te", "tem", "ter", "teu", "teus", "tua",
        "tuas", "tudo", "um", "uma", "você", "vocês", "vos", "à",
        "às", "é", "são"
    ];

    /// <summary>Gets the built-in Dutch stop word list.</summary>
    public static readonly IReadOnlyList<string> Dutch =
    [
        "aan", "al", "alles", "als", "altijd", "andere", "ben", "bij",
        "daar", "dan", "dat", "de", "der", "deze", "die", "dit", "doch",
        "doen", "door", "dus", "een", "eens", "en", "er", "ge", "geen",
        "geweest", "haar", "had", "heb", "hebben", "heeft", "hem",
        "het", "hier", "hij", "hoe", "hun", "iemand", "iets", "ik",
        "in", "is", "ja", "je", "kan", "komen", "kunnen", "maar",
        "me", "meer", "men", "met", "mij", "mijn", "moet", "na",
        "naar", "niet", "niets", "nog", "nu", "of", "om", "omdat",
        "onder", "ons", "ook", "op", "over", "reeds", "te", "tegen",
        "toch", "toen", "tot", "u", "uit", "uw", "van", "veel",
        "voor", "want", "waren", "was", "wat", "we", "werd", "wezen",
        "wie", "wij", "wil", "worden", "wordt", "ze", "zei", "zelf",
        "zich", "zij", "zijn", "zo", "zonder", "zou"
    ];

    /// <summary>Gets the built-in Russian stop word list.</summary>
    public static readonly IReadOnlyList<string> Russian =
    [
        "а", "без", "более", "бы", "был", "была", "были", "было",
        "быть", "в", "вам", "вас", "весь", "во", "вот", "все",
        "всего", "всех", "вы", "где", "да", "даже", "для", "до",
        "его", "ее", "если", "есть", "еще", "же", "за", "здесь",
        "и", "из", "или", "им", "их", "к", "как", "ко", "когда",
        "кто", "ли", "либо", "мне", "может", "мой", "моя", "мы",
        "на", "надо", "наш", "не", "него", "нее", "нет", "ни",
        "них", "но", "ну", "о", "об", "однако", "он", "она",
        "они", "оно", "от", "по", "под", "при", "с", "со",
        "так", "также", "такой", "там", "те", "тем", "то",
        "того", "тоже", "той", "только", "том", "ты", "у",
        "уже", "хотя", "чего", "чей", "чем", "что", "чтобы",
        "чье", "чья", "эта", "эти", "это", "я"
    ];

    /// <summary>
    /// Gets the built-in Greek stop word list, in normal spelling. Fold the words too when the text is folded, as the
    /// <c>el</c> analyser does.
    /// </summary>
    /// <remarks>From Apache Lucene, which writes them without accents.</remarks>
    public static readonly IReadOnlyList<string> Greek =
    [
        "ο", "η", "το", "οι", "τα", "του", "της", "των", "τον", "την",
        "και", "κι", "κ", "είμαι", "είσαι", "είναι", "είμαστε", "είστε",
        "στο", "στον", "στη", "στην", "μα", "αλλά", "από", "για", "προς",
        "με", "σε", "ως", "παρά", "αντί", "κατά", "μετά", "θα", "να",
        "δε", "δεν", "μη", "μην", "επί", "ενώ", "εάν", "αν", "τότε",
        "που", "πως", "ποιος", "ποια", "ποιο", "ποιοι", "ποιες", "ποιων",
        "ποιους", "αυτός", "αυτή", "αυτό", "αυτοί", "αυτών", "αυτούς",
        "αυτές", "αυτά", "εκείνος", "εκείνη", "εκείνο", "εκείνοι",
        "εκείνες", "εκείνα", "εκείνων", "εκείνους", "όπως", "όμως",
        "ίσως", "όσο", "ότι"
    ];

    /// <summary>Gets the built-in Czech stop word list.</summary>
    /// <remarks>From Apache Lucene, without a few ordinary words, such as those for "news" and "new".</remarks>
    public static readonly IReadOnlyList<string> Czech =
    [
        "a", "s", "k", "o", "i", "u", "v", "z", "dnes", "tímto", "budeš",
        "budem", "byli", "jseš", "můj", "svým", "ta", "tomto", "tohle", "tuto",
        "tyto", "jej", "zda", "proč", "máte", "tato", "kam", "tohoto", "kdo",
        "kteří", "mi", "nám", "tom", "tomuto", "mít", "nic", "proto", "kterou",
        "byla", "toho", "protože", "asi", "ho", "naši", "re", "což", "tím",
        "takže", "svých", "její", "svými", "jste", "aj", "tu", "tedy", "teto",
        "bylo", "kde", "ke", "pravé", "ji", "nad", "nejsou", "či", "pod",
        "téma", "mezi", "přes", "ty", "pak", "vám", "ani", "když", "však",
        "neg", "jsem", "tento", "aby", "jsme", "před", "pta", "jejich", "byl",
        "ještě", "až", "bez", "také", "pouze", "první", "vaše", "která", "nás",
        "pokud", "může", "jeho", "své", "jiné", "není", "vás", "jen", "podle",
        "zde", "už", "být", "více", "bude", "již", "než", "který", "by",
        "které", "co", "nebo", "ten", "tak", "má", "při", "od", "po", "jsou",
        "jak", "další", "ale", "si", "se", "ve", "to", "jako", "za", "zpět",
        "ze", "do", "pro", "je", "na", "atd", "atp", "jakmile", "přičemž", "já",
        "on", "ona", "ono", "oni", "ony", "my", "vy", "jí", "mě", "mne", "jemu",
        "tomu", "těm", "těmu", "němu", "němuž", "jehož", "jíž", "jelikož",
        "jež", "jakož", "načež"
    ];

    /// <summary>Gets the built-in Polish stop word list.</summary>
    /// <remarks>From the Carrot2 project, without abbreviations, Roman numerals and the word for "new".</remarks>
    public static readonly IReadOnlyList<string> Polish =
    [
        "i", "u", "aby", "albo", "ale", "ani", "aż", "bardzo", "bez", "bo",
        "bowiem", "by", "byli", "bym", "był", "była", "było", "były", "być",
        "będzie", "będą", "chce", "choć", "co", "coraz", "coś", "czy", "czyli",
        "często", "dla", "do", "gdy", "gdyby", "gdyż", "gdzie", "go", "ich",
        "im", "inne", "iż", "ja", "jak", "jakie", "jako", "je", "jednak",
        "jednym", "jedynie", "jego", "jej", "jest", "jeszcze", "jeśli",
        "jeżeli", "już", "ją", "kiedy", "kilku", "kto", "która", "które",
        "którego", "której", "który", "których", "którym", "którzy", "lat",
        "lecz", "lub", "ma", "mają", "mamy", "mi", "miał", "mimo", "mnie",
        "mogą", "może", "można", "mu", "musi", "na", "nad", "nam", "nas",
        "nawet", "nic", "nich", "nie", "niej", "nim", "niż", "no", "np", "o",
        "od", "ok", "on", "one", "oraz", "pan", "po", "pod", "ponad",
        "ponieważ", "poza", "przed", "przede", "przez", "przy", "raz", "razie",
        "roku", "również", "się", "sobie", "sposób", "swoje", "są", "ta", "tak",
        "takich", "takie", "także", "tam", "te", "tego", "tej", "temu", "ten",
        "teraz", "też", "to", "trzeba", "tu", "tych", "tylko", "tym", "tys",
        "tzw", "tę", "w", "we", "wie", "więc", "wszystko", "wśród", "właśnie",
        "z", "za", "zaś", "ze", "że", "żeby"
    ];

    /// <summary>Gets the built-in Hungarian stop word list.</summary>
    /// <remarks>From Snowball, without the forms of the word for "article".</remarks>
    public static readonly IReadOnlyList<string> Hungarian =
    [
        "a", "ahogy", "ahol", "aki", "akik", "akkor", "alatt", "által",
        "általában", "amely", "amelyek", "amelyekben", "amelyeket", "amelyet",
        "amelynek", "ami", "amit", "amolyan", "amíg", "amikor", "át", "abban",
        "ahhoz", "annak", "arra", "arról", "az", "azok", "azon", "azt", "azzal",
        "azért", "aztán", "azután", "azonban", "bár", "be", "belül", "benne",
        "csak", "de", "e", "eddig", "egész", "egy", "egyes", "egyetlen",
        "egyéb", "egyik", "egyre", "ekkor", "el", "elég", "ellen", "elő",
        "először", "előtt", "első", "én", "éppen", "ebben", "ehhez", "emilyen",
        "ennek", "erre", "ez", "ezt", "ezek", "ezen", "ezzel", "ezért", "és",
        "fel", "felé", "hanem", "hiszen", "hogy", "hogyan", "igen", "így",
        "illetve", "ill", "ilyen", "ilyenkor", "ison", "ismét", "itt", "jó",
        "jól", "jobban", "kell", "kellett", "keresztül", "keressünk", "ki",
        "kívül", "között", "közül", "legalább", "lehet", "lehetett", "legyen",
        "lenne", "lenni", "lesz", "lett", "maga", "magát", "majd", "már", "más",
        "másik", "meg", "még", "mellett", "mert", "mely", "melyek", "mi", "mit",
        "míg", "miért", "milyen", "mikor", "minden", "mindent", "mindenki",
        "mindig", "mint", "mintha", "mivel", "most", "nagy", "nagyobb",
        "nagyon", "ne", "néha", "nekem", "neki", "nem", "néhány", "nélkül",
        "nincs", "olyan", "ott", "össze", "ő", "ők", "őket", "pedig", "persze",
        "rá", "s", "saját", "sem", "semmi", "sok", "sokat", "sokkal", "számára",
        "szemben", "szerint", "szinte", "talán", "tehát", "teljes", "tovább",
        "továbbá", "több", "úgy", "ugyanis", "új", "újabb", "újra", "után",
        "utána", "utolsó", "vagy", "vagyis", "valaki", "valami", "valamint",
        "való", "vagyok", "van", "vannak", "volt", "voltam", "voltak",
        "voltunk", "vissza", "vele", "viszont", "volna"
    ];

    /// <summary>Gets the built-in Romanian stop word list.</summary>
    /// <remarks>By Jacques Savoy. Has both spellings of ș and ț.</remarks>
    public static readonly IReadOnlyList<string> Romanian =
    [
        "acea", "aceasta", "această", "aceea", "acei", "aceia", "acel", "acela",
        "acele", "acelea", "acest", "acesta", "aceste", "acestea", "acești",
        "aceşti", "aceștia", "aceştia", "acolo", "acum", "ai", "aia", "aibă",
        "aici", "al", "ăla", "ale", "alea", "ălea", "altceva", "altcineva",
        "am", "ar", "are", "aș", "aş", "așadar", "aşadar", "asemenea", "asta",
        "ăsta", "astăzi", "astea", "ăstea", "ăștia", "ăştia", "asupra", "ați",
        "aţi", "au", "avea", "avem", "aveți", "aveţi", "azi", "bine", "bucur",
        "bună", "ca", "că", "căci", "când", "care", "cărei", "căror", "cărui",
        "cât", "câte", "câți", "câţi", "către", "câtva", "ce", "cel", "ceva",
        "chiar", "cînd", "cine", "cineva", "cît", "cîte", "cîți", "cîţi",
        "cîtva", "contra", "cu", "cum", "cumva", "curând", "curînd", "da", "dă",
        "dacă", "dar", "datorită", "de", "deci", "deja", "deoarece", "departe",
        "deși", "deşi", "din", "dinaintea", "dintr", "dintre", "drept", "după",
        "ea", "ei", "el", "ele", "eram", "este", "ești", "eşti", "eu", "face",
        "fără", "fi", "fie", "fiecare", "fii", "fim", "fiți", "fiţi", "iar",
        "ieri", "îi", "îl", "îmi", "împotriva", "în", "înainte", "înaintea",
        "încât", "încît", "încotro", "între", "întrucât", "întrucît", "îți",
        "îţi", "la", "lângă", "le", "li", "lîngă", "lor", "lui", "mă", "mâine",
        "mea", "mei", "mele", "mereu", "meu", "mi", "mine", "mult", "multă",
        "mulți", "mulţi", "ne", "nicăieri", "nici", "nimeni", "niște", "nişte",
        "noastră", "noastre", "noi", "noștri", "noştri", "nostru", "nu", "ori",
        "oricând", "oricare", "oricât", "orice", "oricînd", "oricine", "oricît",
        "oricum", "oriunde", "până", "pe", "pentru", "peste", "pînă", "poate",
        "pot", "prea", "prima", "primul", "prin", "printr", "sa", "să", "săi",
        "sale", "sau", "său", "se", "și", "şi", "sînt", "sîntem", "sînteți",
        "sînteţi", "spre", "sub", "sunt", "suntem", "sunteți", "sunteţi", "ta",
        "tăi", "tale", "tău", "te", "ți", "ţi", "ție", "ţie", "tine", "toată",
        "toate", "tot", "toți", "toţi", "totuși", "totuşi", "tu", "un", "una",
        "unde", "undeva", "unei", "unele", "uneori", "unor", "vă", "vi",
        "voastră", "voastre", "voi", "voștri", "voştri", "vostru", "vouă",
        "vreo", "vreun"
    ];

    /// <summary>Gets the built-in Swedish stop word list.</summary>
    /// <remarks>From Snowball.</remarks>
    public static readonly IReadOnlyList<string> Swedish =
    [
        "och", "det", "att", "i", "en", "jag", "hon", "som", "han", "på", "den",
        "med", "var", "sig", "för", "så", "till", "är", "men", "ett", "om",
        "hade", "de", "av", "icke", "mig", "du", "henne", "då", "sin", "nu",
        "har", "inte", "hans", "honom", "skulle", "hennes", "där", "min", "man",
        "ej", "vid", "kunde", "något", "från", "ut", "när", "efter", "upp",
        "vi", "dem", "vara", "vad", "över", "än", "dig", "kan", "sina", "här",
        "ha", "mot", "alla", "under", "någon", "eller", "allt", "mycket",
        "sedan", "ju", "denna", "själv", "detta", "åt", "utan", "varit", "hur",
        "ingen", "mitt", "ni", "bli", "blev", "oss", "din", "dessa", "några",
        "deras", "blir", "mina", "samma", "vilken", "er", "sådan", "vår",
        "blivit", "dess", "inom", "mellan", "sådant", "varför", "varje",
        "vilka", "ditt", "vem", "vilket", "sitt", "sådana", "vart", "dina",
        "vars", "vårt", "våra", "ert", "era", "vilkas"
    ];

    /// <summary>Gets the built-in Danish stop word list.</summary>
    /// <remarks>From Snowball.</remarks>
    public static readonly IReadOnlyList<string> Danish =
    [
        "og", "i", "jeg", "det", "at", "en", "den", "til", "er", "som", "på",
        "de", "med", "han", "af", "for", "ikke", "der", "var", "mig", "sig",
        "men", "et", "har", "om", "vi", "min", "havde", "ham", "hun", "nu",
        "over", "da", "fra", "du", "ud", "sin", "dem", "os", "op", "man",
        "hans", "hvor", "eller", "hvad", "skal", "selv", "her", "alle", "vil",
        "blev", "kunne", "ind", "når", "være", "dog", "noget", "ville", "jo",
        "deres", "efter", "ned", "skulle", "denne", "end", "dette", "mit",
        "også", "under", "have", "dig", "anden", "hende", "mine", "alt",
        "meget", "sit", "sine", "vor", "mod", "disse", "hvis", "din", "nogle",
        "hos", "blive", "mange", "ad", "bliver", "hendes", "været", "thi",
        "jer", "sådan"
    ];

    /// <summary>Gets the built-in Norwegian stop word list.</summary>
    /// <remarks>From Snowball. Has words of both Bokmål and Nynorsk.</remarks>
    public static readonly IReadOnlyList<string> Norwegian =
    [
        "og", "i", "jeg", "det", "at", "en", "et", "den", "til", "er", "som",
        "på", "de", "med", "han", "av", "ikke", "ikkje", "der", "så", "var",
        "meg", "seg", "men", "ett", "har", "om", "vi", "min", "mitt", "ha",
        "hadde", "hun", "nå", "over", "da", "ved", "fra", "du", "ut", "sin",
        "dem", "oss", "opp", "man", "kan", "hans", "hvor", "eller", "hva",
        "skal", "selv", "sjøl", "her", "alle", "vil", "bli", "ble", "blei",
        "blitt", "kunne", "inn", "når", "være", "kom", "noen", "noe", "ville",
        "dere", "deres", "kun", "ja", "etter", "ned", "skulle", "denne", "for",
        "deg", "si", "sine", "sitt", "mot", "å", "meget", "hvorfor", "dette",
        "disse", "uten", "hvordan", "ingen", "din", "ditt", "blir", "samme",
        "hvilken", "hvilke", "sånn", "inni", "mellom", "vår", "hver", "hvem",
        "vors", "hvis", "både", "bare", "enn", "fordi", "før", "mange", "også",
        "slik", "vært", "båe", "begge", "siden", "dykk", "dykkar", "dei",
        "deira", "deires", "deim", "di", "då", "eg", "ein", "eit", "eitt",
        "elles", "honom", "hjå", "ho", "hoe", "henne", "hennar", "hennes",
        "hoss", "hossen", "ingi", "inkje", "korleis", "korso", "kva", "kvar",
        "kvarhelst", "kven", "kvi", "kvifor", "me", "medan", "mi", "mine",
        "mykje", "no", "nokon", "noka", "nokor", "noko", "nokre", "sia",
        "sidan", "so", "somt", "somme", "um", "upp", "vere", "vore", "verte",
        "vort", "varte", "vart"
    ];

    /// <summary>Gets the built-in Finnish stop word list.</summary>
    /// <remarks>From Snowball.</remarks>
    public static readonly IReadOnlyList<string> Finnish =
    [
        "olla", "olen", "olet", "on", "olemme", "olette", "ovat", "ole", "oli",
        "olisi", "olisit", "olisin", "olisimme", "olisitte", "olisivat", "olit",
        "olin", "olimme", "olitte", "olivat", "ollut", "olleet", "en", "et",
        "ei", "emme", "ette", "eivät", "minä", "minun", "minut", "minua",
        "minussa", "minusta", "minuun", "minulla", "minulta", "minulle", "sinä",
        "sinun", "sinut", "sinua", "sinussa", "sinusta", "sinuun", "sinulla",
        "sinulta", "sinulle", "hän", "hänen", "hänet", "häntä", "hänessä",
        "hänestä", "häneen", "hänellä", "häneltä", "hänelle", "me", "meidän",
        "meidät", "meitä", "meissä", "meistä", "meihin", "meillä", "meiltä",
        "meille", "te", "teidän", "teidät", "teitä", "teissä", "teistä",
        "teihin", "teillä", "teiltä", "teille", "he", "heidän", "heidät",
        "heitä", "heissä", "heistä", "heihin", "heillä", "heiltä", "heille",
        "tämä", "tämän", "tätä", "tässä", "tästä", "tähän", "tällä", "tältä",
        "tälle", "tänä", "täksi", "tuo", "tuon", "tuota", "tuossa", "tuosta",
        "tuohon", "tuolla", "tuolta", "tuolle", "tuona", "tuoksi", "se", "sen",
        "sitä", "siinä", "siitä", "siihen", "sillä", "siltä", "sille", "siksi",
        "nämä", "näiden", "näitä", "näissä", "näistä", "näihin", "näillä",
        "näiltä", "näille", "näinä", "näiksi", "nuo", "noiden", "noita",
        "noissa", "noista", "noihin", "noilla", "noilta", "noille", "noina",
        "noiksi", "ne", "niiden", "niitä", "niissä", "niistä", "niihin",
        "niillä", "niiltä", "niille", "niinä", "niiksi", "kuka", "kenen",
        "kenet", "ketä", "kenessä", "kenestä", "keneen", "kenellä", "keneltä",
        "kenelle", "kenenä", "keneksi", "ketkä", "keiden", "keitä", "keissä",
        "keistä", "keihin", "keillä", "keiltä", "keille", "keinä", "keiksi",
        "mikä", "minkä", "mitä", "missä", "mistä", "mihin", "millä", "miltä",
        "mille", "miksi", "mitkä", "joka", "jonka", "jota", "jossa", "josta",
        "johon", "jolla", "jolta", "jolle", "jona", "joksi", "jotka", "joiden",
        "joita", "joissa", "joista", "joihin", "joilla", "joilta", "joille",
        "joina", "joiksi", "että", "ja", "jos", "koska", "kuin", "mutta",
        "niin", "sekä", "tai", "vaan", "vai", "vaikka", "kanssa", "mukaan",
        "noin", "poikki", "yli", "kun", "nyt", "itse"
    ];

    /// <summary>Gets the built-in Arabic stop word list.</summary>
    public static readonly IReadOnlyList<string> Arabic =
    [
        "من", "في", "على", "إلى", "عن", "مع", "هذا", "هذه", "ذلك",
        "تلك", "هو", "هي", "هم", "هن", "أنا", "أنت", "أنتم", "نحن",
        "كان", "كانت", "كانوا", "يكون", "تكون", "قد", "قال", "قالت",
        "لا", "لم", "لن", "ليس", "إن", "أن", "لأن", "حتى", "إذا",
        "عند", "بعد", "قبل", "حين", "ثم", "أو", "و", "ف", "ب", "ل",
        "كل", "بعض", "غير", "أكثر", "أقل", "جدا", "فقط", "حيث",
        "كيف", "متى", "أين", "ما", "من", "لماذا", "التي", "الذي",
        "الذين", "اللواتي", "اللاتي", "كما", "لكن", "بل", "إلا"
    ];

    /// <summary>Gets the built-in Chinese stop word list.</summary>
    public static readonly IReadOnlyList<string> Chinese =
    [
        "的", "了", "在", "是", "我", "有", "和", "就", "不", "人",
        "都", "一", "一个", "上", "也", "很", "到", "说", "要", "去",
        "你", "会", "着", "没有", "看", "好", "自己", "这", "那", "它",
        "他", "她", "我们", "你们", "他们", "她们", "什么", "这个",
        "那个", "这些", "那些", "但", "但是", "因为", "所以", "如果",
        "虽然", "然后", "还", "只", "就是", "已经", "可以", "对", "把",
        "被", "从", "用", "而", "与", "及", "或", "并", "啊", "吧",
        "呢", "吗", "嗯", "哦"
    ];

    /// <summary>Gets the built-in Japanese stop word list.</summary>
    public static readonly IReadOnlyList<string> Japanese =
    [
        // Particles
        "は", "が", "を", "に", "で", "と", "も", "の", "へ", "や",
        "か", "な", "ね", "よ", "わ", "ぞ", "ぜ", "さ", "ら", "て",
        "から", "まで", "より", "ので", "のに", "けど", "けれど",
        "ながら", "ところ", "ため", "だけ", "しか", "ほど", "など",
        // Copulas & auxiliaries
        "だ", "です", "ます", "ない", "ぬ", "ん", "たい", "らしい",
        "ようだ", "そうだ", "だろう", "でしょう", "かも", "はず",
        // Common verbs used as function words
        "いる", "ある", "する", "なる", "できる", "もらう", "あげる",
        "くれる", "おく", "みる", "しまう", "いく", "くる",
        // Pronouns & demonstratives
        "これ", "それ", "あれ", "この", "その", "あの", "ここ", "そこ",
        "あそこ", "私", "僕", "俺", "彼", "彼女", "あなた", "君",
        // Conjunctions & adverbs
        "また", "そして", "しかし", "でも", "だが", "ただ", "また",
        "さらに", "それに", "なお", "つまり", "すなわち", "なぜなら",
        "もし", "たとえ", "ように", "ために", "について", "として",
        // Numbers / counters used as function words
        "一", "二", "三", "何", "どの", "どれ", "どこ", "誰", "いつ",
        "どう", "なぜ", "いくつ", "いくら"
    ];

    /// <summary>Gets the built-in Korean stop word list.</summary>
    public static readonly IReadOnlyList<string> Korean =
    [
        // Particles
        "이", "가", "을", "를", "은", "는", "의", "에", "에서",
        "로", "으로", "와", "과", "도", "만", "까지", "부터",
        "에게", "한테", "께", "처럼", "보다", "마다", "조차",
        // Copulas & endings
        "이다", "입니다", "이에요", "예요", "았", "었", "겠",
        "ㄴ다", "는다", "ㄹ다", "지", "고", "며", "면",
        // Common pronouns & demonstratives
        "나", "저", "너", "그", "그녀", "우리", "저희",
        "이것", "그것", "저것", "여기", "거기", "저기",
        // Common adverbs & conjunctions
        "그리고", "그러나", "하지만", "그래서", "따라서",
        "그런데", "또한", "또", "아직", "이미", "정말",
        "매우", "너무", "좀", "더", "덜", "가장", "모두",
        // Common verbs used as function words
        "있다", "없다", "하다", "되다", "같다", "보다"
    ];

    /// <summary>Gets the built-in Slovak stop word list.</summary>
    public static readonly IReadOnlyList<string> Slovak =
    [
        "a", "aby", "aj", "ak", "aká", "akáže", "aké", "akéže", "akého", "akéhože",
        "akej", "akejže", "akému", "akémuže", "ako", "akože", "akom", "akomže", "akou", "akouže",
        "akú", "akúže", "akých", "akýchže", "akým", "akýmže", "akými", "akýmiže", "ale", "alebo",
        "ani", "áno", "asi", "až", "ba", "bez", "bezo", "bol", "bola", "boli",
        "bolo", "bude", "budem", "budeme", "budeš", "budete", "budú", "by", "byť", "cez",
        "cezo", "čej", "či", "čí", "čia", "čie", "čieho", "čiemu", "čím", "čími",
        "čiu", "čo", "čoho", "čom", "čomu", "čou", "ďalšia", "ďalšie", "ďalšieho", "ďalšiemu",
        "ďalšiu", "ďalší", "ďalších", "ďalším", "ďalšími", "ďalšou", "dnes", "do", "ho", "ešte",
        "i", "iba", "ich", "im", "iná", "inej", "iné", "iného", "inému", "iní",
        "inom", "inú", "iný", "iných", "inými", "ja", "je", "jeho", "jej", "jemu",
        "ju", "k", "ká", "káže", "kam", "kamže", "každá", "každé", "každému", "každí",
        "každou", "každú", "každý", "každých", "každým", "každými", "kde", "keď", "kej", "kejže",
        "ké", "kéže", "kie", "kieho", "kiehože", "kiemu", "kiemuže", "kieže", "koho", "kom",
        "komu", "kou", "kouže", "kto", "ktorá", "ktorej", "ktoré", "ktorí", "ktorou", "ktorú",
        "ktorý", "ktorých", "ktorým", "ktorými", "ku", "kú", "kúže", "ký", "kýho", "kýhože",
        "kým", "kýmu", "kýmuže", "kýže", "lebo", "leda", "ledaže", "len", "ma", "má",
        "majú", "mám", "máme", "máš", "máte", "mať", "medzi", "mi", "mne", "mnou",
        "mňa", "moj", "moje", "mojej", "mojich", "mojim", "mojimi", "mojou", "moju", "môcť",
        "môj", "môjho", "môže", "môžem", "môžeme", "môžeš", "môžete", "môžu", "mu", "musieť",
        "musí", "musia", "musím", "musíme", "musíte", "musíš", "my", "na", "nad", "nado",
        "nám", "nami", "nás", "náš", "naša", "naše", "našej", "nášho", "naši", "našich",
        "našim", "našimi", "našou", "ne", "neho", "nech", "nej", "nejaká", "nejaké", "nejakého",
        "nejakej", "nejakému", "nejakom", "nejakou", "nejakú", "nejakých", "nejakým", "nejakými", "nemu", "než",
        "nich", "nič", "ničím", "ničoho", "ničom", "ničomu", "nie", "niektorá", "niektoré", "niektorého",
        "niektorej", "niektorému", "niektorom", "niektorou", "niektorú", "niektorý", "niektorých", "niektorým", "niektorými", "nim",
        "nimi", "ním", "ňom", "ňou", "ňu", "o", "od", "odo", "on", "ona",
        "oni", "ono", "ony", "oň", "oňho", "po", "pod", "podo", "podľa", "pokiaľ",
        "potom", "popod", "popri", "poza", "práve", "pre", "prečo", "preto", "pretože", "pred",
        "predo", "pri", "s", "sa", "si", "sme", "so", "som", "ste", "sú",
        "svoj", "svoja", "svoje", "svojho", "svojich", "svojim", "svojím", "svojimi", "svojou", "svoju",
        "ta", "tá", "tam", "tak", "takže", "táto", "teda", "tej", "ten", "tento",
        "tiež", "tí", "tie", "tieto", "títo", "to", "toho", "tohto", "tom", "tomto",
        "tomu", "tomuto", "toto", "tou", "touto", "tu", "tú", "túto", "tvoj", "tvoja",
        "tvoje", "tvojej", "tvojho", "tvoji", "tvojich", "tvojím", "tvojimi", "ty", "tých", "tým",
        "tými", "týmto", "už", "v", "vám", "vami", "vás", "váš", "vaša", "vaše",
        "vašej", "vášho", "vaši", "vašich", "vašim", "vaším", "viac", "vo", "však", "všetci",
        "všetka", "všetko", "všetky", "všetok", "vy", "z", "za", "začo", "začože", "zo",
        "že"
    ];

    /// <summary>
    /// Gets the stop word list for a BCP 47 language code, or <see langword="null"/>
    /// if the language is not supported.
    /// </summary>
    /// <param name="languageCode">
    /// A BCP 47 language tag, e.g. <c>"en"</c>, <c>"fr"</c>, <c>"zh"</c>.
    /// Region subtags are ignored — <c>"pt-BR"</c> resolves to <see cref="Portuguese"/>.
    /// </param>
    public static IReadOnlyList<string>? ForLanguage(string languageCode)
    {
        // Normalise: strip region subtag so "pt-BR", "zh-Hans", etc. resolve cleanly.
        var tag = languageCode.Split('-')[0].ToLowerInvariant();

        return tag switch
        {
            "en" => English,
            "fr" => French,
            "de" => German,
            "es" => Spanish,
            "it" => Italian,
            "pt" => Portuguese,
            "nl" => Dutch,
            "ru" => Russian,
            "ar" => Arabic,
            "el" => Greek,
            "cs" => Czech,
            "pl" => Polish,
            "hu" => Hungarian,
            "ro" => Romanian,
            "sv" => Swedish,
            "da" => Danish,
            "no" or "nb" or "nn" => Norwegian,
            "fi" => Finnish,
            "zh" => Chinese,
            "ja" => Japanese,
            "ko" => Korean,
            "sk" => Slovak,
            _ => null
        };
    }

    /// <summary>
    /// Returns all supported BCP 47 language codes.
    /// </summary>
    public static IReadOnlyList<string> SupportedLanguages { get; } =
    [
        "en", "fr", "de", "es", "it", "pt", "nl", "ru", "ar", "zh", "ja", "ko", "sk", "el",
        "cs", "pl", "hu", "ro", "sv", "da", "no", "fi"
    ];
}
