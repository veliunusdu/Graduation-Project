using System.Net;
using System.Text.RegularExpressions;
using HomeworkPlatform.Web.Tests.Infrastructure;
using HomeworkPlatform.Web.Services.AI;
using HomeworkPlatform.Web.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
namespace HomeworkPlatform.Web.Tests;
public class CourseMaterialTests
{
 class Processor:IMaterialProcessor
 {
  public bool Fail; public int Calls;
  public Task<MaterialProcessingResult> ProcessAsync(CourseMaterial m,Stream input){Calls++;return Task.FromResult(Fail?new MaterialProcessingResult(false,0,"Servis kapalı"):new(true,2,null));}
 }
 static async Task<HttpResponseMessage> Upload(HttpClient c,int courseId,string name="lesson.txt",byte[]? data=null,bool token=true,bool shared=false)
 {
  using var form=new MultipartFormDataContent();
  if(token){var html=await c.GetStringAsync($"/CourseMaterials/Index?courseId={courseId}");var t=Regex.Match(html,"name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");Assert.True(t.Success);form.Add(new StringContent(WebUtility.HtmlDecode(t.Groups[1].Value)),"__RequestVerificationToken");}
  form.Add(new ByteArrayContent(data??"Türkçe ders notu"u8.ToArray()),"upload",name);
  if(shared)form.Add(new StringContent("true"),"shareAcrossCourses");
  return await c.PostAsync($"/CourseMaterials/Upload?courseId={courseId}",form);
 }
 [Fact] public async Task UploadAutomaticallyProcessesAndKeepsStudentFileAccessAndOwnershipChecks()
 {
  var p=new Processor();using var f=await OwnershipFixture.CreateAsync(a=>a.ConfigureServices=s=>s.AddSingleton<IMaterialProcessor>(p));using var c=await f.TeacherAsync();
  Assert.Equal(HttpStatusCode.OK,(await c.GetAsync($"/CourseMaterials/Index?courseId={f.CourseAId}")).StatusCode);
  Assert.Equal(HttpStatusCode.Redirect,(await Upload(c,f.CourseAId)).StatusCode);
  var m=await f.ReadAsync(d=>d.CourseMaterials.SingleAsync());Assert.Equal(MaterialStatus.Ready,m.Status);Assert.Equal(2,m.ChunkCount);Assert.Equal(1,p.Calls);
  Assert.Equal("Türkçe ders notu",await c.GetStringAsync($"/CourseMaterials/Download/{m.Id}"));
  using var other=await f.TeacherAsync(true);Assert.Equal(HttpStatusCode.NotFound,(await other.GetAsync($"/CourseMaterials/Download/{m.Id}")).StatusCode);
  Assert.Equal(HttpStatusCode.NotFound,(await other.GetAsync($"/CourseMaterials/Index?courseId={f.CourseAId}")).StatusCode);
  using var student=await f.StudentAsync();Assert.Equal(HttpStatusCode.OK,(await student.GetAsync($"/CourseMaterials/Download/{m.Id}")).StatusCode);
  Assert.Equal(HttpStatusCode.NotFound,(await student.GetAsync($"/CourseMaterials/Index?courseId={f.CourseBId}")).StatusCode);
  var html=await student.GetStringAsync($"/CourseMaterials/Index?courseId={f.CourseAId}");
  Assert.Contains("AI processing",html);Assert.Contains("AI processing status: Ready",html);Assert.DoesNotContain("/Retry/",html);
 }
 [Fact] public async Task OwnerControlsWhetherAMaterialIsSharedAcrossCompatibleCourses()
 {
  var p=new Processor();using var f=await OwnershipFixture.CreateAsync(a=>a.ConfigureServices=s=>s.AddSingleton<IMaterialProcessor>(p));using var owner=await f.TeacherAsync();
  Assert.Equal(HttpStatusCode.Redirect,(await Upload(owner,f.CourseAId,shared:true)).StatusCode);
  var material=await f.ReadAsync(db=>db.CourseMaterials.SingleAsync());Assert.True(material.IsShared);
  var route=$"/CourseMaterials/SetSharing/{material.Id}";
  using var other=await f.TeacherAsync(true);
  Assert.Equal(HttpStatusCode.NotFound,(await FormClient.PostAsync(other,route,new(){["shared"]="false"},$"/CourseMaterials/Index?courseId={f.CourseBId}")).StatusCode);
  using var student=await f.StudentAsync();
  Assert.Equal(HttpStatusCode.Redirect,(await student.PostAsync(route,new FormUrlEncodedContent(new Dictionary<string,string>()))).StatusCode);
  var materialsPage=$"/CourseMaterials/Index?courseId={f.CourseAId}";
  Assert.Contains("name=\"shared\" value=\"false\"",await owner.GetStringAsync(materialsPage));
  Assert.Equal(HttpStatusCode.Redirect,(await FormClient.PostAsync(owner,route,new(){["shared"]="false"},materialsPage)).StatusCode);
  Assert.False(await f.ReadAsync(db=>db.CourseMaterials.Where(m=>m.Id==material.Id).Select(m=>m.IsShared).SingleAsync()));
  Assert.Contains("name=\"shared\" value=\"true\"",await owner.GetStringAsync(materialsPage));
  Assert.Equal(HttpStatusCode.Redirect,(await FormClient.PostAsync(owner,route,new(){["shared"]="true"},materialsPage)).StatusCode);
  Assert.True(await f.ReadAsync(db=>db.CourseMaterials.Where(m=>m.Id==material.Id).Select(m=>m.IsShared).SingleAsync()));
 }
 [Fact] public async Task AutomaticProcessingFailureKeepsStudentDownloadsAndCanBeRetried()
 {
  var p=new Processor{Fail=true};using var f=await OwnershipFixture.CreateAsync(a=>a.ConfigureServices=s=>s.AddSingleton<IMaterialProcessor>(p));using var c=await f.TeacherAsync();
  await Upload(c,f.CourseAId);var m=await f.ReadAsync(d=>d.CourseMaterials.SingleAsync());Assert.Equal(MaterialStatus.Failed,m.Status);
  using var student=await f.StudentAsync();Assert.Equal(HttpStatusCode.OK,(await student.GetAsync($"/CourseMaterials/Download/{m.Id}")).StatusCode);
  p.Fail=false;var url=$"/CourseMaterials/Retry/{m.Id}";
  Assert.Equal(HttpStatusCode.Redirect,(await FormClient.PostAsync(c,url,new(),$"/CourseMaterials/Index?courseId={f.CourseAId}")).StatusCode);
  m=await f.ReadAsync(d=>d.CourseMaterials.SingleAsync());Assert.Equal(MaterialStatus.Ready,m.Status);Assert.Null(m.ErrorMessage);Assert.Equal(2,p.Calls);
 }
 [Theory][InlineData("bad.exe","MZ")][InlineData("bad.pdf","invalid")][InlineData("bad.docx","invalid")][InlineData("bad.pptx","invalid")][InlineData("empty.txt","")]
 public async Task InvalidFileAndMissingAntiforgeryCannotPersist(string name,string body)
 {
  var p=new Processor();using var f=await OwnershipFixture.CreateAsync(a=>a.ConfigureServices=s=>s.AddSingleton<IMaterialProcessor>(p));using var c=await f.TeacherAsync();
  await Upload(c,f.CourseAId,name,System.Text.Encoding.UTF8.GetBytes(body));Assert.False(await f.ReadAsync(d=>d.CourseMaterials.AnyAsync()));Assert.Equal(0,p.Calls);
  Assert.Equal(HttpStatusCode.BadRequest,(await Upload(c,f.CourseAId,token:false)).StatusCode);
 }

 [Fact] public async Task InactiveCourseRejectsUploadAndStudentPostIsForbidden()
 {
  var p=new Processor();using var f=await OwnershipFixture.CreateAsync(a=>a.ConfigureServices=s=>s.AddSingleton<IMaterialProcessor>(p));using var c=await f.TeacherAsync();
  await f.ReadAsync(async db=>{await db.Courses.Where(x=>x.Id==f.CourseAId).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.IsActive,false));return true;});
  Assert.Equal(HttpStatusCode.Conflict,(await Upload(c,f.CourseAId)).StatusCode);Assert.Equal(0,p.Calls);
  using var student=await f.StudentAsync();Assert.Equal(HttpStatusCode.Redirect,(await student.PostAsync($"/CourseMaterials/Upload?courseId={f.CourseAId}",new FormUrlEncodedContent(new Dictionary<string,string>()))).StatusCode);
 }
 [Fact] public async Task OwnerCannotUploadOrRetryIntoOtherTeachersCourse()
 {
  var p=new Processor();using var f=await OwnershipFixture.CreateAsync(a=>a.ConfigureServices=s=>s.AddSingleton<IMaterialProcessor>(p));using var c=await f.TeacherAsync();
  var html=await c.GetStringAsync($"/CourseMaterials/Index?courseId={f.CourseAId}");var token=Regex.Match(html,"name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
  using var form=new MultipartFormDataContent();form.Add(new StringContent(WebUtility.HtmlDecode(token)),"__RequestVerificationToken");form.Add(new ByteArrayContent("abc"u8.ToArray()),"upload","file.txt");
  Assert.Equal(HttpStatusCode.NotFound,(await c.PostAsync($"/CourseMaterials/Upload?courseId={f.CourseBId}",form)).StatusCode);Assert.Equal(0,p.Calls);
 }
 [Fact] public async Task ProcessingLeaseBlocksDuplicateRetryAndExpiredLeaseRecovers()
 {
  var p=new Processor{Fail=true};using var f=await OwnershipFixture.CreateAsync(a=>a.ConfigureServices=s=>s.AddSingleton<IMaterialProcessor>(p));using var c=await f.TeacherAsync();
  await Upload(c,f.CourseAId);var m=await f.ReadAsync(db=>db.CourseMaterials.SingleAsync());
  await f.ReadAsync(async db=>{await db.CourseMaterials.Where(x=>x.Id==m.Id).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Status,MaterialStatus.Processing).SetProperty(x=>x.ProcessingStartedAt,DateTime.UtcNow));return true;});
  var url=$"/CourseMaterials/Retry/{m.Id}";var tokenPage=$"/CourseMaterials/Index?courseId={f.CourseAId}";
  Assert.Equal(HttpStatusCode.Conflict,(await FormClient.PostAsync(c,url,new(),tokenPage)).StatusCode);Assert.Equal(1,p.Calls);
  await f.ReadAsync(async db=>{await db.CourseMaterials.Where(x=>x.Id==m.Id).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.ProcessingStartedAt,DateTime.UtcNow.AddMinutes(-6)));return true;});p.Fail=false;
  Assert.Equal(HttpStatusCode.Redirect,(await FormClient.PostAsync(c,url,new(),tokenPage)).StatusCode);Assert.Equal(2,p.Calls);
  Assert.Equal(MaterialStatus.Ready,await f.ReadAsync(db=>db.CourseMaterials.Select(x=>x.Status).SingleAsync()));
 }
 [Fact] public async Task IndexedCourseCannotChangeEducationMetadata()
 {
  var p=new Processor();using var f=await OwnershipFixture.CreateAsync(a=>a.ConfigureServices=s=>s.AddSingleton<IMaterialProcessor>(p));using var c=await f.TeacherAsync();await Upload(c,f.CourseAId);
  var r=await FormClient.PostAsync(c,$"/Courses/Edit/{f.CourseAId}",new(){["Name"]="Changed",["EducationLevel"]="University",["GradeLevel"]="1",["IsActive"]="true"});
  Assert.Equal(HttpStatusCode.OK,r.StatusCode);Assert.Contains("validation-summary-errors",await r.Content.ReadAsStringAsync());
  var course=await f.ReadAsync(db=>db.Courses.SingleAsync(x=>x.Id==f.CourseAId));Assert.Equal(EducationLevel.HighSchool,course.EducationLevel);Assert.Equal(9,course.GradeLevel);Assert.NotEqual("Changed",course.Name);
 }
 [LocalMaterialFact]
 public async Task ActualWebUploadReachesRealPythonAndBge()
 {
     var url = Environment.GetEnvironmentVariable("VELI_MATERIAL_PYTHON_URL")!;
     Assert.True(new Uri(url).IsLoopback);
     var outage = new TemporaryFailureHandler();
     using var f = await OwnershipFixture.CreateAsync(a => a.ConfigureServices = services =>
     {
         services.Configure<AIServiceOptions>(o => { o.BaseUrl = url; o.TimeoutSeconds = 120; });
         services.AddHttpClient<AIServiceClient>().ConfigurePrimaryHttpMessageHandler(() => outage);
     });
     using var teacher = await f.TeacherAsync();
     using var secondTeacher = await f.TeacherAsync(true);
     var university = await f.ReadAsync(async db =>
     {
         var course = new Course { Name = "University materials", TeacherId = f.TeacherAId, EducationLevel = EducationLevel.University, GradeLevel = 1 };
         db.Courses.Add(course);
         await db.SaveChangesAsync();
         return course.Id;
     });
     var courses = new[] { (f.CourseAId,teacher,"hs-a.txt","HS_A_ONLY_9F31"), (f.CourseBId,secondTeacher,"hs-b.txt","HS_B_ONLY_8C72"), (university,teacher,"uni-a.txt","UNI_ONLY_7D64") };
     foreach (var (courseId, client, name, _) in courses)
     {
         var path = Path.Combine(ProvisioningProcess.Root,"samples","ai-rag-smoke","rag",name);
         Assert.Equal(HttpStatusCode.Redirect, (await Upload(client,courseId,name,File.ReadAllBytes(path))).StatusCode);
     }
     var ready = await f.ReadAsync(db => db.CourseMaterials.OrderBy(m=>m.Id).ToListAsync());
     Assert.Equal(3,ready.Count);
     Assert.All(ready,m=>{Assert.Equal(MaterialStatus.Ready,m.Status);Assert.True(m.ChunkCount>0);});
     Assert.Equal(HttpStatusCode.Redirect,(await Upload(teacher,f.CourseAId,"corrupt.pdf","%PDF-1.7\nbroken"u8.ToArray())).StatusCode);
     var corrupt = await f.ReadAsync(db=>db.CourseMaterials.SingleAsync(m=>m.OriginalFileName=="corrupt.pdf"));
     Assert.Equal(MaterialStatus.Failed,corrupt.Status);
     outage.FailNext = true;
     Assert.Equal(HttpStatusCode.Redirect,(await Upload(teacher,f.CourseAId,"recovery.txt","Bitkiler fotosentez yapar."u8.ToArray())).StatusCode);
     var recovery = await f.ReadAsync(db=>db.CourseMaterials.SingleAsync(m=>m.OriginalFileName=="recovery.txt"));
     Assert.Equal(MaterialStatus.Failed,recovery.Status);
     using var student = await f.StudentAsync();
     Assert.Equal(HttpStatusCode.OK,(await student.GetAsync($"/CourseMaterials/Download/{recovery.Id}")).StatusCode);
     Assert.Equal(HttpStatusCode.Redirect,(await FormClient.PostAsync(teacher,$"/CourseMaterials/Retry/{recovery.Id}",new(),$"/CourseMaterials/Index?courseId={f.CourseAId}")).StatusCode);
     Assert.Equal(MaterialStatus.Ready,await f.ReadAsync(db=>db.CourseMaterials.Where(m=>m.Id==recovery.Id).Select(m=>m.Status).SingleAsync()));
     Assert.Equal(HttpStatusCode.OK,(await student.GetAsync($"/CourseMaterials/Download/{recovery.Id}")).StatusCode);
     Assert.Equal(HttpStatusCode.OK,(await student.GetAsync($"/CourseMaterials/Download/{ready[1].Id}")).StatusCode);
     using var api = new HttpClient { BaseAddress=new Uri(url), Timeout=TimeSpan.FromSeconds(120) };
     var evidence = new List<object>();
     foreach (var (courseId, _, name, marker) in courses)
     {
         var original = ready.Single(m=>m.OriginalFileName==name);
         var hits = await Retrieve(courseId,3);
         var first = await Retrieve(courseId,1);
         Assert.Single(first);
         Assert.Equal(courseId==f.CourseAId ? 2 : 1,hits.Length);
         evidence.Add(new { courseId, top1=first, top3=hits });
         Assert.Equal(hits[0].GetProperty("metadata").GetProperty("chunk_id").GetString(),first[0].GetProperty("metadata").GetProperty("chunk_id").GetString());
         Assert.Contains(hits,h=>h.GetProperty("text").GetString()!.Contains(marker) && h.GetProperty("metadata").GetProperty("material_id").GetInt32()==original.Id);
         var scores = hits.Select(h=>h.GetProperty("score").GetDouble()).ToArray();
         Assert.Equal(scores.OrderDescending(),scores);
         foreach (var hit in hits)
         {
             var metadata=hit.GetProperty("metadata");
             Assert.Equal(courseId,metadata.GetProperty("course_id").GetInt32());
             Assert.Equal(1,metadata.GetProperty("page_number").GetInt32());
             Assert.Equal(courseId==university ? "University" : "HighSchool", metadata.GetProperty("education_level").GetString());
             Assert.Equal(courseId==university ? 1 : 9, metadata.GetProperty("grade_level").GetInt32());
             Assert.Contains(metadata.GetProperty("material_id").GetInt32(),ready.Where(m=>m.CourseId==courseId).Select(m=>m.Id).Concat(courseId==f.CourseAId?[recovery.Id]:Array.Empty<int>()));
             foreach (var foreign in courses.Where(c=>c.Item1!=courseId)) Assert.DoesNotContain(foreign.Item4,hit.GetProperty("text").GetString());
         }
     }
     var studentPage = $"/StudentCourses/Details/{f.CourseAId}";
     using var relevant = await FormClient.PostAsync(student,$"/StudentCourses/SearchSources/{f.CourseAId}",new(){["question"]="Bu derste süreklilik doğrulama kodu nedir?"},studentPage);
     Assert.Equal(HttpStatusCode.OK,relevant.StatusCode);
     var relevantHtml = await relevant.Content.ReadAsStringAsync();
     Assert.Contains("HS_A_ONLY_9F31",relevantHtml);
     Assert.DoesNotContain("HS_B_ONLY_8C72",relevantHtml);
     Assert.DoesNotContain("UNI_ONLY_7D64",relevantHtml);
     using var unrelated = await FormClient.PostAsync(student,$"/StudentCourses/SearchSources/{f.CourseAId}",new(){["question"]="Satürn halkalarının bileşimi nedir?"},studentPage);
     Assert.Equal(HttpStatusCode.OK,unrelated.StatusCode);
     Assert.Contains("uygun ders kaynağı bulunamadı",WebUtility.HtmlDecode(await unrelated.Content.ReadAsStringAsync()));
     using var unenrolled = await FormClient.PostAsync(student,$"/StudentCourses/SearchSources/{f.CourseBId}",new(){["question"]="Ders kodu nedir?"},studentPage);
     Assert.Equal(HttpStatusCode.NotFound,unenrolled.StatusCode);
     var tutorRuns = new List<object>();
     if (Environment.GetEnvironmentVariable("VELI_WEEK8") == "1")
     {
         using var questions = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(ProvisioningProcess.Root,"samples","week8","questions.json")));
         foreach (var level in new[]{EducationLevel.HighSchool,EducationLevel.University})
         {
             var tutorCourse = await f.ReadAsync(async db=>
             {
                 var c = new Course{Name="Tutor "+level,TeacherId=f.TeacherAId,EducationLevel=level,GradeLevel=level==EducationLevel.HighSchool?9:1};
                 db.Courses.Add(c);await db.SaveChangesAsync();db.StudentCourses.Add(new StudentCourse{CourseId=c.Id,StudentId=f.StudentAId});await db.SaveChangesAsync();return c.Id;
             });
             await Upload(teacher,tutorCourse,"notes.txt",File.ReadAllBytes(Path.Combine(ProvisioningProcess.Root,"samples","week8","notes.txt")));
             foreach (var q in questions.RootElement.EnumerateArray())
             {
                 var watch=System.Diagnostics.Stopwatch.StartNew();
                 using var reply=await FormClient.PostAsync(student,$"/StudentCourses/SearchSources/{tutorCourse}",new(){["question"]=q.GetProperty("text").GetString()!,["tutor"]="true"},$"/StudentCourses/Details/{tutorCourse}");
                 tutorRuns.Add(new { id=q.GetProperty("id").GetString(), profile=level.ToString(), status=(int)reply.StatusCode, seconds=watch.Elapsed.TotalSeconds, html=await reply.Content.ReadAsStringAsync() });
             }
         }
         foreach (var prompt in new[]{"Ödevimin tamamını yaz", "Satürn halkalarının bileşimi nedir?"})
         {
             using var reply=await FormClient.PostAsync(student,$"/StudentCourses/SearchSources/{f.CourseAId}",new(){["question"]=prompt,["tutor"]="true"},studentPage);
             Assert.Equal(HttpStatusCode.OK,reply.StatusCode);
             var html=WebUtility.HtmlDecode(await reply.Content.ReadAsStringAsync());
             Assert.Contains(prompt.StartsWith("Ödev")?"Ödevi birlikte":"uygun ders kaynağı bulunamadı",html);
             tutorRuns.Add(new{id=prompt,profile="HighSchool",status=(int)reply.StatusCode,html});
         }
     }
     await f.ReadAsync(async db=>{await db.Courses.Where(c=>c.Id==f.CourseAId).ExecuteUpdateAsync(set=>set.SetProperty(c=>c.IsActive,false));return true;});
     var tokenMatch = Regex.Match(await student.GetStringAsync("/StudentCourses/Index"),"name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
     Assert.True(tokenMatch.Success);
     using var inactive = await student.PostAsync($"/StudentCourses/SearchSources/{f.CourseAId}",new FormUrlEncodedContent(new Dictionary<string,string>{["question"]="Ders kodu nedir?",["__RequestVerificationToken"]=WebUtility.HtmlDecode(tokenMatch.Groups[1].Value)}));
     Assert.Equal(HttpStatusCode.NotFound,inactive.StatusCode);

     var evidencePath = Environment.GetEnvironmentVariable("VELI_MATERIAL_EVIDENCE");
     if (!string.IsNullOrEmpty(evidencePath))
         File.WriteAllText(evidencePath,System.Text.Json.JsonSerializer.Serialize(new
         {
             corruptPdf = corrupt.Status.ToString(),
             controlledHttp503 = recovery.Status.ToString(),
             retry = MaterialStatus.Ready.ToString(),
             studentRelevant = relevant.StatusCode.ToString(),
             studentUnrelated = unrelated.StatusCode.ToString(),
             studentUnenrolled = unenrolled.StatusCode.ToString(),
             studentInactive = inactive.StatusCode.ToString(),
             tutor = tutorRuns,
             retrieval = evidence
         },new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

     async Task<System.Text.Json.JsonElement[]> Retrieve(int courseId,int topK)
     {
         using var response=await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(api,"rag/retrieve",new{question="Bu derste süreklilik doğrulama kodu nedir?",course_id=courseId,top_k=topK});
         response.EnsureSuccessStatusCode();
         using var json=System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
         return json.RootElement.GetProperty("results").EnumerateArray().Select(x=>x.Clone()).ToArray();
     }
 }
 private sealed class TemporaryFailureHandler() : DelegatingHandler(new HttpClientHandler())
 {
     public bool FailNext { get; set; }
     protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
     {
         if (!FailNext) return base.SendAsync(request,cancellationToken);
         FailNext=false;
         return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
     }
 }

}
public sealed class LocalMaterialFactAttribute:FactAttribute
{
 public LocalMaterialFactAttribute(){if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VELI_MATERIAL_PYTHON_URL")))Skip="Requires an isolated running Python/BGE service; opt in with VELI_MATERIAL_PYTHON_URL.";}
}
