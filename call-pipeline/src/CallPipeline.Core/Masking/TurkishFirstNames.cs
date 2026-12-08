namespace CallPipeline.Core.Masking;

// Common Turkish first names. Words that are also everyday nouns (Deniz, Yıldız, Umut...) are left out
// on purpose; titled names ("X Bey") are caught separately.
public static class TurkishFirstNames
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        "Ahmet", "Mehmet", "Mustafa", "Ali", "Hüseyin", "Hasan", "İbrahim", "İsmail", "Osman", "Yusuf",
        "Murat", "Ömer", "Ramazan", "Halil", "Süleyman", "Abdullah", "Mahmut", "Recep", "Salih", "Fatih",
        "Kadir", "Emre", "Emir", "Hakan", "Burak", "Serkan", "Volkan", "Onur", "Tolga", "Cem", "Can",
        "Kerem", "Kaan", "Berk", "Arda", "Efe", "Eren", "Mert", "Ozan", "Oğuz", "Barış", "Tuna", "Utku",
        "Yunus", "Yiğit", "Alper", "Erkan", "Gökhan", "Sinan", "Tarık", "Taner", "Levent", "Cenk", "Koray",
        "Batuhan", "Furkan", "Enes", "Emirhan", "Selim", "Serdar", "Uğur", "Orhan", "Erdem", "Doruk",
        "Fatma", "Ayşe", "Emine", "Hatice", "Zeynep", "Elif", "Meryem", "Şerife", "Zehra", "Sultan",
        "Hanife", "Merve", "Esra", "Büşra", "Kübra", "Özlem", "Derya", "Ebru", "Gamze", "Seda", "Burcu",
        "Gizem", "Tuğba", "Aslı", "Ceren", "Defne", "Ece", "Ela", "Eylül", "İrem", "Melis", "Nazlı",
        "Selin", "Simge", "Sude", "Zehra", "Buse", "Damla", "Dilara", "Ezgi", "Pınar", "Sevgi", "Sibel",
        "Songül", "Gül", "Hülya", "Leyla", "Melek", "Nur", "Ayla", "Aylin", "Berna", "Canan", "Çiğdem",
    };
}
