using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Perpetual Excel release families and the current Microsoft 365 function set.</summary>
public enum ExcelFunctionVersion
{
    Excel97To2003, Excel2007, Excel2010, Excel2013, Excel2016, Excel2019, Excel2021, Excel2024, Microsoft365
}

public enum WorkbookFunctionSupport { Local, Subset, PreserveOnly, ServiceUnavailable, Unknown }

public enum WorkbookFunctionService { None, Translation, RemoteImage, Web, Cube, MarketData, RealTimeData }

/// <summary>Availability in Excel and calculation in Works are independent. Signatures use invariant formula syntax.</summary>
public sealed record WorkbookFunctionDefinition(string Name, string Signature, ExcelFunctionVersion MinimumVersion,
    WorkbookFunctionSupport Support, WorkbookFunctionService Service, bool UsesFuturePrefix);

/// <summary>One source for worksheet function discovery, package prefixes and compatibility inspection.</summary>
public static class WorkbookFunctionCatalog
{
    public static ImmutableArray<WorkbookFunctionDefinition> Functions { get; } =
        Define().OrderBy(item => item.Name, StringComparer.Ordinal).ToImmutableArray();

    private static readonly FrozenDictionary<string, WorkbookFunctionDefinition> ByName =
        Functions.ToFrozenDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);

    public static WorkbookFunctionDefinition? Find(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return ByName.GetValueOrDefault(CanonicalName(name.Trim()));
    }

    internal static string CanonicalName(string name)
    {
        if (name.StartsWith("_xlfn.", StringComparison.OrdinalIgnoreCase)) name = name[6..];
        if (name.StartsWith("_xlws.", StringComparison.OrdinalIgnoreCase)) name = name[6..];
        return name;
    }

    public static string VersionLabel(ExcelFunctionVersion version) => version switch
    {
        ExcelFunctionVersion.Excel97To2003 => "Excel 97–2003",
        ExcelFunctionVersion.Microsoft365 => "Microsoft 365",
        _ when Enum.IsDefined(version) => "Excel " + version.ToString()[5..],
        _ => throw new ArgumentOutOfRangeException(nameof(version))
    };

    private static IEnumerable<WorkbookFunctionDefinition> Define()
    {
        const ExcelFunctionVersion legacy = ExcelFunctionVersion.Excel97To2003;
        const ExcelFunctionVersion v2007 = ExcelFunctionVersion.Excel2007;
        const ExcelFunctionVersion v2010 = ExcelFunctionVersion.Excel2010;
        const ExcelFunctionVersion v2013 = ExcelFunctionVersion.Excel2013;
        const ExcelFunctionVersion v2019 = ExcelFunctionVersion.Excel2019;
        const ExcelFunctionVersion v2021 = ExcelFunctionVersion.Excel2021;
        const ExcelFunctionVersion v2024 = ExcelFunctionVersion.Excel2024;
        const ExcelFunctionVersion m365 = ExcelFunctionVersion.Microsoft365;
        const WorkbookFunctionSupport preserve = WorkbookFunctionSupport.PreserveOnly;
        const WorkbookFunctionSupport subset = WorkbookFunctionSupport.Subset;
        var result = new List<WorkbookFunctionDefinition>();

        void Register(ExcelFunctionVersion version, string names, string parameters,
            WorkbookFunctionSupport support = WorkbookFunctionSupport.Local,
            WorkbookFunctionService service = WorkbookFunctionService.None)
        {
            foreach (var name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                result.Add(new(name, $"{name}({parameters})", version,
                    service == WorkbookFunctionService.None ? support : WorkbookFunctionSupport.ServiceUnavailable,
                    service, version >= v2010));
        }

        Register(m365, "GROUPBY", "row_fields,values,function,[field_headers],[total_depth],[sort_order],[filter_array],[field_relationship]", preserve);
        Register(m365, "PIVOTBY", "row_fields,col_fields,values,function,[field_headers],[row_total_depth],[row_sort_order],[col_total_depth],[col_sort_order],[filter_array],[relative_to]", preserve);
        Register(m365, "REGEXTEST", "text,pattern,[case_sensitivity]", subset);
        Register(m365, "REGEXEXTRACT", "text,pattern,[return_mode],[case_sensitivity]", subset);
        Register(m365, "REGEXREPLACE", "text,pattern,replacement,[occurrence],[case_sensitivity]", subset);
        Register(m365, "TRANSLATE", "text,[source_language],[target_language]", service: WorkbookFunctionService.Translation);
        Register(m365, "DETECTLANGUAGE", "text", service: WorkbookFunctionService.Translation);
        Register(m365, "FIELDVALUE", "value,field_name", subset);
        Register(v2024, "IMAGE", "source,[alt_text],[sizing],[height],[width]", service: WorkbookFunctionService.RemoteImage);
        Register(m365, "STOCKHISTORY", "stock,start_date,[end_date],[interval],[headers],[property0],…", service: WorkbookFunctionService.MarketData);
        Register(v2013, "WEBSERVICE", "url", service: WorkbookFunctionService.Web);
        Register(v2013, "FILTERXML", "xml,xpath", preserve);
        Register(v2013, "ENCODEURL", "text", preserve);
        Register(legacy, "RTD", "progID,server,topic1,[topic2],…", service: WorkbookFunctionService.RealTimeData);
        Register(v2007, "CUBEVALUE", "connection,[member_expression1],…", service: WorkbookFunctionService.Cube);
        Register(v2007, "CUBEMEMBER", "connection,member_expression,[caption]", service: WorkbookFunctionService.Cube);
        Register(v2007, "CUBEMEMBERPROPERTY", "connection,member_expression,property", service: WorkbookFunctionService.Cube);
        Register(v2007, "CUBEKPIMEMBER", "connection,kpi_name,kpi_property,[caption]", service: WorkbookFunctionService.Cube);
        Register(v2007, "CUBERANKEDMEMBER", "connection,set_expression,rank,[caption]", service: WorkbookFunctionService.Cube);
        Register(v2007, "CUBESET", "connection,set_expression,[caption],[sort_order],[sort_by]", service: WorkbookFunctionService.Cube);
        Register(v2007, "CUBESETCOUNT", "set", service: WorkbookFunctionService.Cube);

        Register(v2024, "BYROW BYCOL", "array,lambda", preserve);
        Register(v2024, "CHOOSECOLS", "array,col_num1,[col_num2],…", preserve);
        Register(v2024, "CHOOSEROWS", "array,row_num1,[row_num2],…", preserve);
        Register(v2024, "EXPAND", "array,rows,[columns],[pad_with]", preserve);
        Register(v2024, "MAKEARRAY", "rows,cols,lambda", preserve);
        Register(v2024, "WRAPCOLS WRAPROWS", "vector,wrap_count,[pad_with]", preserve);
        Register(v2024, "TAKE DROP", "array,rows,[columns]");
        Register(v2024, "HSTACK VSTACK", "array1,[array2],…");
        Register(v2024, "TOROW TOCOL", "array,[ignore],[scan_by_column]");
        Register(v2024, "LAMBDA", "[parameter1],…,calculation", subset);
        Register(v2024, "MAP", "array1,[array2],…,lambda", subset);
        Register(v2024, "REDUCE SCAN", "[initial_value],array,lambda", subset);
        Register(v2024, "ISOMITTED", "argument");
        Register(v2024, "TEXTBEFORE TEXTAFTER", "text,delimiter,[instance_num],[match_mode],[match_end],[if_not_found]");
        Register(v2024, "TEXTSPLIT", "text,col_delimiter,[row_delimiter],[ignore_empty],[match_mode],[pad_with]");
        Register(v2021, "LET", "name1,name_value1,[name2,name_value2],…,calculation");
        Register(v2021, "FILTER", "array,include,[if_empty]");
        Register(v2021, "SORT", "array,[sort_index],[sort_order],[by_col]");
        Register(v2021, "SORTBY", "array,by_array1,[sort_order1],[by_array2,sort_order2],…");
        Register(v2021, "UNIQUE", "array,[by_col],[exactly_once]");
        Register(v2021, "SEQUENCE", "rows,[columns],[start],[step]");
        Register(v2021, "RANDARRAY", "[rows],[columns],[min],[max],[whole_number]");
        Register(v2021, "XLOOKUP", "lookup_value,lookup_array,return_array,[if_not_found],[match_mode],[search_mode]", subset);
        Register(v2021, "XMATCH", "lookup_value,lookup_array,[match_mode],[search_mode]", subset);
        Register(v2019, "TEXTJOIN", "delimiter,ignore_empty,text1,[text2],…");
        Register(v2019, "CONCAT", "text1,[text2],…");
        Register(v2019, "IFS", "logical_test1,value_if_true1,[logical_test2,value_if_true2],…", preserve);
        Register(v2019, "SWITCH", "expression,value1,result1,[value2,result2],…,[default]", preserve);
        Register(v2019, "MAXIFS MINIFS", "range,criteria_range1,criteria1,[criteria_range2,criteria2],…", preserve);
        Register(ExcelFunctionVersion.Excel2016, "FORECAST.LINEAR", "x,known_ys,known_xs");
        Register(v2013, "DAYS", "end_date,start_date");
        Register(v2013, "UNICHAR", "number");
        Register(v2013, "UNICODE", "text");
        Register(v2013, "NUMBERVALUE", "text,[decimal_separator],[group_separator]", subset);
        Register(v2010, "WORKDAY.INTL", "start_date,days,[weekend],[holidays]");
        Register(v2010, "NETWORKDAYS.INTL", "start_date,end_date,[weekend],[holidays]");
        Register(v2010, "COVARIANCE.P COVARIANCE.S", "array1,array2");
        Register(v2010, "VAR.P VAR.S STDEV.P STDEV.S", "number1,[number2],…");
        Register(v2010, "NORM.DIST", "x,mean,standard_dev,cumulative");
        Register(v2010, "NORM.S.DIST", "z,cumulative");
        Register(v2010, "NORM.INV", "probability,mean,standard_dev");
        Register(v2010, "NORM.S.INV", "probability");
        Register(v2010, "T.DIST", "x,deg_freedom,cumulative");
        Register(v2010, "T.DIST.RT T.DIST.2T", "x,deg_freedom");
        Register(v2010, "T.INV T.INV.2T", "probability,deg_freedom");
        Register(v2010, "F.DIST", "x,deg_freedom1,deg_freedom2,cumulative");
        Register(v2010, "F.DIST.RT", "x,deg_freedom1,deg_freedom2");
        Register(v2010, "F.INV F.INV.RT", "probability,deg_freedom1,deg_freedom2");
        Register(v2010, "T.TEST", "array1,array2,tails,type");
        Register(v2010, "F.TEST", "array1,array2");
        Register(legacy, "TDIST", "x,deg_freedom,tails");
        Register(legacy, "TINV", "probability,deg_freedom");
        Register(legacy, "TTEST", "array1,array2,tails,type");
        Register(legacy, "FDIST", "x,deg_freedom1,deg_freedom2");
        Register(legacy, "FINV", "probability,deg_freedom1,deg_freedom2");
        Register(legacy, "FTEST", "array1,array2");
        Register(v2007, "IFERROR", "value,value_if_error");
        Register(v2013, "IFNA", "value,value_if_na");
        Register(v2007, "AVERAGEIF", "range,criteria,[average_range]");
        Register(v2007, "SUMIFS AVERAGEIFS", "range,criteria_range1,criteria1,[criteria_range2,criteria2],…");
        Register(v2007, "COUNTIFS", "criteria_range1,criteria1,[criteria_range2,criteria2],…");

        Register(legacy, "DAVERAGE DCOUNT DCOUNTA DGET DMAX DMIN DPRODUCT DSTDEV DSTDEVP DSUM DVAR DVARP", "database,field,criteria", preserve);
        Register(legacy, "CONVERT", "number,from_unit,to_unit", preserve);
        Register(legacy, "COMPLEX", "real_num,i_num,[suffix]", preserve);
        Register(legacy, "IMABS IMAGINARY IMARGUMENT IMCONJUGATE IMCOS IMEXP IMLN IMLOG10 IMLOG2 IMREAL IMSIN IMSQRT", "inumber", preserve);
        Register(v2013, "IMCOSH IMCOT IMCSC IMCSCH IMSEC IMSECH IMSINH IMTAN", "inumber", preserve);
        Register(legacy, "IMDIV IMSUB", "inumber1,inumber2", preserve);
        Register(legacy, "IMSUM IMPRODUCT", "inumber1,[inumber2],…", preserve);
        Register(legacy, "IMPOWER", "inumber,number", preserve);
        Register(legacy, "BIN2DEC HEX2DEC OCT2DEC", "number", preserve);
        Register(legacy, "BIN2HEX BIN2OCT DEC2BIN DEC2HEX DEC2OCT HEX2BIN HEX2OCT OCT2BIN OCT2HEX", "number,[places]", preserve);
        Register(v2013, "BITAND BITOR BITXOR", "number1,number2", preserve);
        Register(v2013, "BITLSHIFT BITRSHIFT", "number,shift_amount", preserve);
        Register(legacy, "BESSELI BESSELJ BESSELK BESSELY", "x,n", preserve);
        Register(legacy, "DELTA", "number1,[number2]", preserve);
        Register(legacy, "GESTEP", "number,[step]", preserve);
        Register(legacy, "ERF", "lower_limit,[upper_limit]", preserve);
        Register(legacy, "ERFC", "x", preserve);
        Register(v2010, "ERF.PRECISE ERFC.PRECISE", "x", preserve);
        Register(legacy, "CELL", "info_type,[reference]", preserve);
        Register(legacy, "INFO", "type_text", preserve);
        Register(legacy, "ERROR.TYPE ISEVEN ISODD N TYPE", "value", preserve);
        Register(v2013, "ISFORMULA", "reference", preserve);
        Register(v2013, "SHEET", "[value]", preserve);
        Register(v2013, "SHEETS", "[reference]", preserve);
        Register(legacy, "ISREF ISBLANK ISERR ISERROR ISLOGICAL ISNA ISNONTEXT ISNUMBER ISTEXT", "value");

        // BIFF can encode these built-ins even though the evaluator does not yet calculate them.
        Register(legacy, "PI", "", preserve);
        Register(legacy, "SIN COS TAN ATAN EXP LN LOG10 SIGN ASIN ACOS FACT SINH COSH TANH ASINH ACOSH ATANH EVEN ODD", "number", preserve);
        Register(legacy, "RADIANS DEGREES", "angle", preserve);
        Register(legacy, "ATAN2", "x_num,y_num", preserve);
        Register(legacy, "LOG", "number,[base]", preserve);
        Register(legacy, "TRUNC", "number,[num_digits]", preserve);
        Register(legacy, "ROUNDUP ROUNDDOWN", "number,num_digits", preserve);
        Register(legacy, "WEEKDAY", "serial_number,[return_type]", preserve);
        Register(legacy, "CHOOSE", "index_num,value1,[value2],…", preserve);
        Register(legacy, "MDETERM MINVERSE", "array", preserve);
        Register(legacy, "RANK", "number,ref,[order]", preserve);
        Register(legacy, "ADDRESS", "row_num,column_num,[abs_num],[a1],[sheet_text]", preserve);
        Register(legacy, "MEDIAN AVEDEV", "number1,[number2],…", preserve);
        Register(legacy, "FREQUENCY", "data_array,bins_array", preserve);
        Register(legacy, "COMBIN", "number,number_chosen", preserve);
        Register(legacy, "CEILING FLOOR", "number,significance", preserve);
        Register(legacy, "LARGE SMALL PERCENTILE", "array,k", preserve);
        Register(legacy, "COUNTBLANK", "range", preserve);

        Register(legacy, "SUM MIN MAX AVERAGE COUNT PRODUCT VAR VARP STDEV STDEVP", "number1,[number2],…");
        Register(legacy, "COUNTA", "value1,[value2],…");
        Register(legacy, "SUMIF", "range,criteria,[sum_range]");
        Register(legacy, "COUNTIF", "range,criteria");
        Register(legacy, "SUBTOTAL", "function_num,ref1,[ref2],…");
        Register(legacy, "SUMPRODUCT", "array1,[array2],…");
        Register(legacy, "TRANSPOSE", "array");
        Register(legacy, "MMULT CORREL PEARSON RSQ COVAR", "array1,array2");
        Register(legacy, "SLOPE INTERCEPT", "known_ys,known_xs");
        Register(legacy, "FORECAST", "x,known_ys,known_xs");
        Register(legacy, "NORMDIST", "x,mean,standard_dev,cumulative");
        Register(legacy, "NORMSDIST", "z");
        Register(legacy, "NORMINV", "probability,mean,standard_dev");
        Register(legacy, "NORMSINV", "probability");
        Register(legacy, "IF", "logical_test,value_if_true,[value_if_false]");
        Register(legacy, "AND OR", "logical1,[logical2],…");
        Register(legacy, "NOT", "logical");
        Register(legacy, "ABS INT SQRT", "number");
        Register(legacy, "ROUND", "number,num_digits");
        Register(legacy, "MOD", "number,divisor");
        Register(legacy, "POWER", "number,power");
        Register(legacy, "TRUE FALSE NA RAND NOW TODAY", "");
        Register(legacy, "CONCATENATE", "text1,[text2],…");
        Register(legacy, "LEN TRIM LOWER UPPER VALUE PROPER CLEAN", "text");
        Register(legacy, "CHAR", "number", subset);
        Register(legacy, "CODE LENB", "text", subset);
        Register(legacy, "T", "value");
        Register(legacy, "REPT", "text,number_times");
        Register(legacy, "MID", "text,start_num,num_chars");
        Register(legacy, "MIDB", "text,start_num,num_bytes", subset);
        Register(legacy, "TEXT", "value,format_text", subset);
        Register(legacy, "SEARCH FIND", "find_text,within_text,[start_num]");
        Register(legacy, "SEARCHB FINDB", "find_text,within_text,[start_num]", subset);
        Register(legacy, "LEFT RIGHT", "text,[num_chars]");
        Register(legacy, "LEFTB RIGHTB", "text,[num_bytes]", subset);
        Register(legacy, "EXACT", "text1,text2");
        Register(legacy, "REPLACE", "old_text,start_num,num_chars,new_text");
        Register(legacy, "REPLACEB", "old_text,start_num,num_bytes,new_text", subset);
        Register(legacy, "SUBSTITUTE", "text,old_text,new_text,[instance_num]");
        Register(legacy, "MATCH", "lookup_value,lookup_array,[match_type]");
        Register(legacy, "LOOKUP", "lookup_value,lookup_vector,[result_vector]", subset);
        Register(legacy, "VLOOKUP", "lookup_value,table_array,col_index_num,[range_lookup]", subset);
        Register(legacy, "HLOOKUP", "lookup_value,table_array,row_index_num,[range_lookup]", subset);
        Register(legacy, "INDEX", "reference,row_num,[column_num],[area_num]", subset);
        Register(legacy, "OFFSET", "reference,rows,cols,[height],[width]");
        Register(legacy, "INDIRECT", "ref_text,[a1]", subset);
        Register(legacy, "AREAS", "reference");
        Register(legacy, "ROW COLUMN", "[reference]");
        Register(legacy, "ROWS COLUMNS", "array");
        Register(legacy, "DATE", "year,month,day");
        Register(legacy, "TIME", "hour,minute,second");
        Register(legacy, "YEAR MONTH DAY HOUR MINUTE SECOND", "serial_number");
        Register(legacy, "DATEVALUE TIMEVALUE", "text");
        Register(legacy, "DATEDIF", "start_date,end_date,unit");
        Register(legacy, "DAYS360", "start_date,end_date,[method]");
        Register(legacy, "YEARFRAC", "start_date,end_date,[basis]");
        Register(legacy, "EDATE EOMONTH", "start_date,months");
        Register(legacy, "WORKDAY", "start_date,days,[holidays]");
        Register(legacy, "NETWORKDAYS", "start_date,end_date,[holidays]");
        Register(legacy, "PV", "rate,nper,pmt,[fv],[type]");
        Register(legacy, "NPER", "rate,pmt,pv,[fv],[type]");
        Register(legacy, "PMT", "rate,nper,pv,[fv],[type]");
        Register(legacy, "FV", "rate,nper,pmt,[pv],[type]");
        Register(legacy, "IPMT PPMT", "rate,per,nper,pv,[fv],[type]");
        Register(legacy, "RATE", "nper,pmt,pv,[fv],[type],[guess]");
        Register(legacy, "NPV", "rate,value1,[value2],…");
        Register(legacy, "IRR", "values,[guess]");
        Register(legacy, "MIRR", "values,finance_rate,reinvest_rate");
        Register(legacy, "XNPV", "rate,values,dates");
        Register(legacy, "XIRR", "values,dates,[guess]");
        return result;
    }
}
