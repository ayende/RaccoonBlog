using System;
using System.Threading.Tasks;
using HibernatingRhinos.Loci.Common.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using RaccoonBlog.Web.Controllers;
using RaccoonBlog.Web.Helpers;
using RaccoonBlog.Web.Infrastructure.Common;
using RaccoonBlog.Web.Infrastructure.OAuth;
using RaccoonBlog.Web.ViewModels;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;

namespace RaccoonBlog.Web.Areas.Admin.Controllers
{
    [Area("Admin")]
    public partial class LoginController : RaccoonController
	{
		private readonly SignInHelper _signInHelper;
		private readonly IConfiguration _configuration;

        public LoginController(
                SignInHelper signInHelper,
                IConfiguration configuration,
                IDocumentStore documentStore,
                IDocumentSession ravenSession)
                : base(documentStore, ravenSession)
        {
            _signInHelper = signInHelper;
            _configuration = configuration;
        }

        [HttpGet]
		public virtual IActionResult Index(string returnUrl)
		{
			if (User.Identity.IsAuthenticated)
			{
				return RedirectFromLoginPage();
			}

			return View(new LogOnModel { ReturnUrl = returnUrl });
		}

		[HttpGet]
		public virtual IActionResult Google(string returnUrl)
		{
			if (GoogleLogin.IsConfigured(_configuration) == false)
				return NotFound("Google sign-in is not configured.");

			// the callback and its cookie work only on the host that is registered with Google
			if (Request.Host.Host != new Uri(OAuthUrls.Issuer).Host)
				return Redirect(OAuthUrls.Issuer + "/admin/login/google" + Request.QueryString);

			var properties = new AuthenticationProperties
			{
				RedirectUri = Url.IsLocalUrl(returnUrl) ? returnUrl : Url.Action("Index", "Posts", new { area = "" }),
				IsPersistent = true
			};
			return Challenge(properties, GoogleDefaults.AuthenticationScheme);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public virtual IActionResult Index(LogOnModel input)
		{
			var user = RavenSession.GetUserByEmail(input.Login);

			if (user == null || user.ValidatePassword(input.Password) == false)
			{
				ModelState.AddModelError("UserNotExistOrPasswordNotMatch",
										 "Email and password do not match to any known user.");
			}
			else if (user.Enabled == false)
			{
				ModelState.AddModelError("NotEnabled", "The user is not enabled");
			}

			if (ModelState.IsValid)
			{
				_signInHelper.SignIn(input, true);
				return RedirectFromLoginPage(input.ReturnUrl);
			}

			return View(new LogOnModel { Login = input.Login, ReturnUrl = input.ReturnUrl });
		}

		private IActionResult RedirectFromLoginPage(string retrunUrl = null)
		{
			if (string.IsNullOrEmpty(retrunUrl) || !Url.IsLocalUrl(retrunUrl))
                return RedirectToAction("Index", "Posts", new { area = "" });
            return Redirect(retrunUrl);
		}

		[HttpGet]
		public virtual async Task<IActionResult> LogOut(string returnurl)
		{
			await _signInHelper.SignOutAsync();
			return RedirectFromLoginPage(returnurl);
		}
		
		public virtual IActionResult CurrentUser()
		{
			if (User.Identity.IsAuthenticated == false)
				return View(new CurrentUserViewModel());

			var user = RavenSession.GetUserByEmail(User.Identity.Name);
			return View(new CurrentUserViewModel { FullName = user.FullName });
		}
	}
}