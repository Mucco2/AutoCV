namespace AutoCV.Data;

public enum CompanyStatus
{
    New,            // fundet, ikke beriget endnu
    Enriched,       // hjemmeside crawlet, e-mail fundet
    NoEmail,        // ingen brugbar e-mail fundet
    Skipped,        // AI vurderede at virksomheden ikke passer
    Drafted,        // ansøgning skrevet, venter på review
    Approved,       // godkendt af dig, klar til afsendelse
    Sent,
    Replied,
    Bounced,
    Rejected,       // du afviste udkastet
    DoNotContact,   // aldrig kontakt igen (fx "nej tak" eller "ingen uopfordrede")
    Error,
    Posting,        // har et jobopslag: CV og ansøgning laves i hånden til opslaget, ikke af AutoCV
}

public class Company
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string? Cvr { get; set; }
    /// <summary>P-nummer (bruges i ansøgningsloggen på lærepladsen.dk).</summary>
    public string? Pnr { get; set; }
    public string? Website { get; set; }

    /// <summary>Normaliseret domæne (fx "firma.dk"). Bruges til at undgå dubletter.</summary>
    public string? Domain { get; set; }

    public string? Address { get; set; }
    public string? PostalCode { get; set; }
    public string? City { get; set; }
    public string? Phone { get; set; }

    /// <summary>Hvor virksomheden blev fundet: laerepladsen, cvr, jobindex, ai-search, manual …</summary>
    public required string Source { get; set; }
    public string? SourceUrl { get; set; }

    /// <summary>Godkendt som lærested til datatekniker (programmering) ifølge lærepladsen.dk.</summary>
    public bool ApprovedTrainingPlace { get; set; }

    /// <summary>Konkret stillingsopslag (læreplads/elev), hvis virksomheden har et.</summary>
    public string? JobAdUrl { get; set; }
    public string? JobAdText { get; set; }

    /// <summary>Fx "Søger aktuelt: Senior .NET-udvikler (Jobindex)". En tjekbar krog til uopfordrede ansøgninger.</summary>
    public string? HiringSignal { get; set; }

    /// <summary>Reklamebeskyttet i CVR. En ansøgning er ikke markedsføring, men flaget gemmes, så du selv kan vælge.</summary>
    public bool AdProtected { get; set; }

    public string? EmployeesInterval { get; set; }
    public string? IndustryCode { get; set; }

    /// <summary>Kontaktperson/e-mail angivet direkte af kilden (fx lærepladsen.dk eller jobopslag).</summary>
    public string? SourceContactName { get; set; }
    public string? SourceContactEmail { get; set; }

    public string? FoundEmails { get; set; }      // kommasepareret
    public string? WebsiteText { get; set; }      // udtræk af hjemmesidens tekst
    public string? TechSignals { get; set; }      // fx "C#, .NET, Azure"
    public bool NoUnsolicited { get; set; }       // hjemmesiden siger "ingen uopfordrede ansøgninger"
    /// <summary>
    /// Ansøgningen indsendes via denne webformular (et opslag eller en "uopfordret ansøgning"-side), ikke på mail.
    /// AutoCV skriver og skræddersyr den som altid, men sender den aldrig: du uploader PDF'erne og trykker "Markér som søgt".
    /// </summary>
    public string? ApplyUrl { get; set; }

    public CompanyStatus Status { get; set; } = CompanyStatus.New;
    public string? StatusNote { get; set; }
    public int? FitScore { get; set; }
    public string? FitReason { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Application? Application { get; set; }
}

public class Application
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public Company Company { get; set; } = null!;

    public required string ToEmail { get; set; }
    public string? ContactName { get; set; }
    public required string Subject { get; set; }
    public required string Body { get; set; }
    public bool IsJobAdReply { get; set; }

    // Skræddersyet CV (AI vælger kun blandt fakta i profile/cv.json)
    public string? CvHeadline { get; set; }
    public string? CvProfile { get; set; }
    public string? CvProjectIds { get; set; }       // kommasepareret, i rækkefølge
    public string? CvHighlightSkills { get; set; }  // kommasepareret

    /// <summary>Ansøgningen som PDF-tekst ("# Overskrift", "## Afsnit", "- punkt").</summary>
    public string? LetterText { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ApprovedAt { get; set; }
    public DateTime? SentAt { get; set; }
    public string? MessageId { get; set; }
    public string? Error { get; set; }

    public DateTime? RepliedAt { get; set; }
    public string? ReplySnippet { get; set; }
    /// <summary>Seneste autosvar ("vi har modtaget din mail"), så det kun vises én gang i indbakke-tjekket.</summary>
    public DateTime? AutoReplyAt { get; set; }
    public DateTime? FollowUpDue { get; set; }
    /// <summary>
    /// Opfølgningen sendes hertil i stedet for <see cref="ToEmail"/>, fx når firmaet har sendt ansøgningen videre
    /// til HR (personale@) med dig på cc. null = samme modtager som ansøgningen.
    /// </summary>
    public string? FollowUpTo { get; set; }
    public DateTime? FollowUpSentAt { get; set; }
    public string? FollowUpMessageId { get; set; }

    /// <summary>Sendt i testtilstand (til dig selv) – tæller ikke som rigtig afsendelse.</summary>
    public int TestSends { get; set; }

    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
}
