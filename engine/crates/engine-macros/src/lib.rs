//! `#[command]`: 関数を、パイプから名前で呼べる形（JSON の引数 → JSON の答え）に包む。
//!
//! - 引数の型が `AppHandle`・`State<'_, T>` のものは、エンジンが渡す。ほかは JSON の引数から読む（名前は camelCase）
//! - 答えは `Result<T, E>` ならそのまま、ほかの型は成功として返す
use proc_macro::TokenStream;
use quote::{format_ident, quote};
use syn::{FnArg, GenericArgument, ItemFn, Pat, PathArguments, ReturnType, Type, parse_macro_input};

fn camel(s: &str) -> String {
    let mut out = String::new();
    let mut up = false;
    for c in s.chars() {
        if c == '_' {
            up = !out.is_empty();
        } else if up {
            out.extend(c.to_uppercase());
            up = false;
        } else {
            out.push(c);
        }
    }
    out
}

fn last_ident(ty: &Type) -> Option<(String, Option<Type>)> {
    let Type::Path(p) = ty else { return None };
    let seg = p.path.segments.last()?;
    let inner = match &seg.arguments {
        PathArguments::AngleBracketed(a) => a.args.iter().find_map(|g| match g {
            GenericArgument::Type(t) => Some(t.clone()),
            _ => None,
        }),
        _ => None,
    };
    Some((seg.ident.to_string(), inner))
}

#[proc_macro_attribute]
pub fn command(_attr: TokenStream, item: TokenStream) -> TokenStream {
    let f = parse_macro_input!(item as ItemFn);
    let name = &f.sig.ident;
    let vis = &f.vis;
    let wrapper = format_ident!("__cmd_{}", name);
    let mut lets = Vec::new();
    let mut call = Vec::new();
    for (i, arg) in f.sig.inputs.iter().enumerate() {
        let FnArg::Typed(a) = arg else { panic!("self は使えません") };
        let v = format_ident!("__a{}", i);
        match last_ident(&a.ty) {
            Some((n, _)) if n == "AppHandle" => lets.push(quote! { let #v = __app.clone(); }),
            Some((n, Some(t))) if n == "State" => lets.push(quote! { let #v = __app.state::<#t>(); }),
            _ => {
                let Pat::Ident(p) = &*a.pat else { panic!("引数には名前を付ける") };
                let key = camel(&p.ident.to_string());
                let ty = &a.ty;
                lets.push(quote! { let #v: #ty = crate::host::arg(&mut __args, #key)?; });
            }
        }
        call.push(quote! { #v });
    }
    let is_result = matches!(&f.sig.output, ReturnType::Type(_, t) if last_ident(t).is_some_and(|(n, _)| n == "Result"));
    let run = if f.sig.asyncness.is_some() { quote! { #name(#(#call),*).await } } else { quote! { #name(#(#call),*) } };
    let ret = if is_result {
        quote! { match #run { Ok(v) => crate::host::to_value(v), Err(e) => Err(e.to_string()) } }
    } else {
        quote! { crate::host::to_value(#run) }
    };
    quote! {
        #f
        #[doc(hidden)]
        #[allow(unused_mut, unused_variables)]
        #vis fn #wrapper(__app: crate::host::AppHandle, mut __args: crate::host::Args) -> crate::host::Reply {
            Box::pin(async move { #(#lets)* #ret })
        }
    }
    .into()
}

struct Paths(syn::punctuated::Punctuated<syn::Path, syn::Token![,]>);
impl syn::parse::Parse for Paths {
    fn parse(input: syn::parse::ParseStream) -> syn::Result<Self> {
        Ok(Self(input.parse_terminated(syn::Path::parse, syn::Token![,])?))
    }
}

/// `handlers![a, m::b]`: 名前からコマンドを呼ぶ `dispatch` と、名前の一覧 `COMMANDS` を作る。
#[proc_macro]
pub fn handlers(input: TokenStream) -> TokenStream {
    let Paths(paths) = parse_macro_input!(input as Paths);
    let mut arms = Vec::new();
    let mut names = Vec::new();
    for p in paths {
        let name = p.segments.last().unwrap().ident.to_string();
        let mut w = p.clone();
        let last = w.segments.last_mut().unwrap();
        last.ident = format_ident!("__cmd_{}", name);
        arms.push(quote! { #name => Some(#w(app.clone(), args)) });
        names.push(name);
    }
    quote! {
        pub fn dispatch(name: &str, app: &crate::host::AppHandle, args: crate::host::Args) -> Option<crate::host::Reply> {
            match name { #(#arms,)* _ => None }
        }
        pub const COMMANDS: &[&str] = &[#(#names),*];
    }
    .into()
}
